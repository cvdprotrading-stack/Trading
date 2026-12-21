//+------------------------------------------------------------------+
//| ChartFeed.mq5 - streams candles to MT5Chart.exe over a socket.   |
//| Setup: Tools > Options > Expert Advisors > tick                  |
//|   "Allow WebRequest for listed URL" and add:  127.0.0.1          |
//| Then compile (F7) and attach to any chart.                       |
//+------------------------------------------------------------------+
#property version "1.20"

input string InpHost = "127.0.0.1";
input int    InpPort = 9090;
input int    InpBars = 500;

string          TFNames[] = {"M1","M5","M15","M30","H1","H4","D1","W1","MN1"};
ENUM_TIMEFRAMES TFVals[]  = {PERIOD_M1,PERIOD_M5,PERIOD_M15,PERIOD_M30,PERIOD_H1,PERIOD_H4,PERIOD_D1,PERIOD_W1,PERIOD_MN1};

// timeframes tried (in order) for volume profiles, like TradingView: first one with < 5000 bars in the range
ENUM_TIMEFRAMES TFSeq[] = {PERIOD_M1,PERIOD_M5,PERIOD_M15,PERIOD_M30,PERIOD_H1,PERIOD_H4,PERIOD_D1};

int             sock = INVALID_HANDLE;
string          curSym;
ENUM_TIMEFRAMES curTf = PERIOD_M1;
bool            needHistory = true;
datetime        lastTry = 0;
string          inbuf = "";

string TfName(ENUM_TIMEFRAMES tf)
{
   for(int i = 0; i < ArraySize(TFVals); i++) if(TFVals[i] == tf) return TFNames[i];
   return "M1";
}

bool TfFromName(string n, ENUM_TIMEFRAMES &tf)
{
   for(int i = 0; i < ArraySize(TFNames); i++) if(TFNames[i] == n) { tf = TFVals[i]; return true; }
   return false;
}

bool Send(string s)
{
   uchar b[];
   int len = StringToCharArray(s, b, 0, -1, CP_UTF8) - 1;
   if(len <= 0) return true;
   return SocketSend(sock, b, len) == len;
}

string BarLine(string tag, const MqlRates &b, int d)
{
   return StringFormat("%s|%I64d|%s|%s|%s|%s|%I64d\n", tag, (long)b.time,
          DoubleToString(b.open, d), DoubleToString(b.high, d),
          DoubleToString(b.low, d),  DoubleToString(b.close, d), (long)b.tick_volume);
}

// broker server time offset from UTC in seconds (rounded to 15 min) - lets the app show any time zone
string ZLine()
{
   int off = (int)(MathRound((double)(TimeTradeServer() - TimeGMT()) / 900.0) * 900.0);
   return StringFormat("Z|%d\n", off);
}

ENUM_TIMEFRAMES TfBySec(int sec)
{
   ENUM_TIMEFRAMES best = PERIOD_M1;
   int bestDiff = 2147483647;
   for(int i = 0; i < ArraySize(TFVals); i++)
   {
      int diff = (int)MathAbs((double)PeriodSeconds(TFVals[i]) - sec);
      if(diff < bestDiff) { bestDiff = diff; best = TFVals[i]; }
   }
   return best;
}

// Sends the lower-timeframe candles for a volume profile range: PS|id|tfSec, P|id|... lines, PE|id
void SendProfile(long id, string sym, ENUM_TIMEFRAMES chartTf, datetime t1, datetime t2)
{
   SymbolSelect(sym, true);
   ENUM_TIMEFRAMES pick = PERIOD_D1;
   for(int i = 0; i < ArraySize(TFSeq); i++)
   {
      int n = Bars(sym, TFSeq[i], t1, t2);
      if(n > 0 && n < 5000) { pick = TFSeq[i]; break; }
   }
   if(PeriodSeconds(pick) > PeriodSeconds(chartTf)) pick = chartTf;   // never coarser than the chart

   MqlRates r[];
   ArraySetAsSeries(r, false);
   int cnt = -1;
   for(int k = 0; k < 5 && cnt <= 0; k++)
   {
      cnt = CopyRates(sym, pick, t1, t2, r);
      if(cnt <= 0) Sleep(150);                    // history may still be loading
   }
   if(cnt <= 0) return;                           // no data: the app keeps using chart candles
   int d = (int)SymbolInfoInteger(sym, SYMBOL_DIGITS);
   if(!Send(StringFormat("PS|%I64d|%d\n", id, PeriodSeconds(pick)))) return;
   string buf = "";
   string tag = "P|" + IntegerToString(id);
   for(int i = 0; i < cnt; i++)
   {
      buf += BarLine(tag, r[i], d);
      if((i % 50) == 49 || i == cnt - 1) { if(!Send(buf)) return; buf = ""; }
   }
   Send(StringFormat("PE|%I64d\n", id));
}

void Connect()
{
   if(sock != INVALID_HANDLE) SocketClose(sock);
   sock = SocketCreate();
   if(sock == INVALID_HANDLE) return;
   if(!SocketConnect(sock, InpHost, InpPort, 1000)) { SocketClose(sock); sock = INVALID_HANDLE; return; }
   string list = "L|";
   for(int i = 0; i < SymbolsTotal(true); i++) { if(i > 0) list += ","; list += SymbolName(i, true); }
   Send(list + "\n");
   needHistory = true;
}

bool SendHistory()
{
   MqlRates r[];
   ArraySetAsSeries(r, false);
   SymbolSelect(curSym, true);
   int n = CopyRates(curSym, curTf, 0, InpBars, r);
   if(n <= 0) return false;                       // data not ready yet - retry next timer
   int d = (int)SymbolInfoInteger(curSym, SYMBOL_DIGITS);
   if(!Send(StringFormat("S|%s|%d|%s\n", curSym, d, TfName(curTf)))) return false;
   if(!Send(ZLine())) return false;
   if(!Send("K|" + DoubleToString(SymbolInfoDouble(curSym, SYMBOL_TRADE_TICK_SIZE), d) + "\n")) return false;
   string buf = "";
   for(int i = 0; i < n; i++)
   {
      buf += BarLine("H", r[i], d);
      if((i % 50) == 49 || i == n - 1) { if(!Send(buf)) return false; buf = ""; }
   }
   return Send("E\n");
}

void ReadCommands()
{
   uint n = SocketIsReadable(sock);
   if(n == 0) return;
   uchar b[];
   ArrayResize(b, (int)n);
   int got = SocketRead(sock, b, n, 50);
   if(got <= 0) return;
   inbuf += CharArrayToString(b, 0, got);
   int p;
   while((p = StringFind(inbuf, "\n")) >= 0)
   {
      string line = StringSubstr(inbuf, 0, p);
      inbuf = StringSubstr(inbuf, p + 1);
      string parts[];
      int np = StringSplit(line, '|', parts);
      if(np == 3 && parts[0] == "SUB")
      {
         ENUM_TIMEFRAMES tf;
         if(SymbolSelect(parts[1], true) && TfFromName(parts[2], tf))
         { curSym = parts[1]; curTf = tf; needHistory = true; }
      }
      else if(np == 6 && parts[0] == "PROF")
         SendProfile(StringToInteger(parts[1]), parts[2], TfBySec((int)StringToInteger(parts[3])),
                     (datetime)StringToInteger(parts[4]), (datetime)StringToInteger(parts[5]));
   }
}

int OnInit()
{
   curSym = _Symbol;
   curTf  = (ENUM_TIMEFRAMES)_Period;
   bool known = false;
   for(int i = 0; i < ArraySize(TFVals); i++) if(TFVals[i] == curTf) known = true;
   if(!known) curTf = PERIOD_M1;
   EventSetMillisecondTimer(250);
   return INIT_SUCCEEDED;
}

void OnDeinit(const int reason)
{
   EventKillTimer();
   if(sock != INVALID_HANDLE) SocketClose(sock);
}

void OnTimer()
{
   if(sock == INVALID_HANDLE || !SocketIsConnected(sock))
   {
      if(TimeLocal() - lastTry >= 3) { lastTry = TimeLocal(); Connect(); }
      return;
   }
   ReadCommands();
   if(needHistory) { if(SendHistory()) needHistory = false; else return; }

   MqlRates r[];
   ArraySetAsSeries(r, false);
   if(CopyRates(curSym, curTf, 0, 2, r) == 2)
   {
      int d = (int)SymbolInfoInteger(curSym, SYMBOL_DIGITS);
      string s = ZLine() + BarLine("B", r[0], d) + BarLine("B", r[1], d);
      MqlTick t;
      if(SymbolInfoTick(curSym, t))
         s += StringFormat("T|%s|%s\n", DoubleToString(t.bid, d), DoubleToString(t.ask, d));
      Send(s);
   }
}
