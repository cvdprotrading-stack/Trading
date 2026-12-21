//+------------------------------------------------------------------+
//| BoxMirror.mq5 - mirrors MT5Chart "Create Box" boxes onto this    |
//| chart (second MT5 terminal, same PC).                            |
//|                                                                  |
//| MT5Chart.exe publishes the boxes that are currently shown in the |
//| app to MT5's shared Common folder file:                          |
//|   %APPDATA%\MetaQuotes\Terminal\Common\Files\MT5ChartBoxes.txt   |
//| one line per box:                                                |
//|   MBOX|id|symbol|time1|time2|high|low|extL|extR|title            |
//| This EA reads that file on a timer and draws each box as a       |
//| rectangle here. When a box hides in the app it leaves the file   |
//| and this EA deletes it here too. With "Possible breaks" ticked   |
//| in the app, only possible-break boxes are mirrored.              |
//|                                                                  |
//| Setup: copy into MQL5\Experts of the second MT5, compile (F7),   |
//| attach to a chart with the SAME symbol name as in the app        |
//| (e.g. XAUUSD on both). Keep MT5Chart running with ChartFeed EA.  |
//+------------------------------------------------------------------+
#property version   "1.00"
#property copyright "MT5Chart Kit"

input string InpFileName        = "MT5ChartBoxes.txt";  // mirror file in Common\Files (written by MT5Chart.exe)
input double InpUpPriceChange   = 0.0;                  // added to the box high on this chart (0 = unchanged)
input double InpDownPriceChange = 0.0;                  // subtracted from the box low on this chart (0 = unchanged)
input string InpMirrorSymbol    = "";                   // symbol name in the app (blank = use this chart's symbol)
input color  InpBoxColor        = clrDeepSkyBlue;       // mirrored box color
input color  InpLabelColor      = clrYellow;            // UP/DN label color
input bool   InpShowLabel       = true;                 // show the UP/DN price-change label on each box
input int    InpTimerMs         = 250;                  // file check interval, ms

string Prefix = "MCB_";   // all objects created by this EA start with this

string RectName(long id) { return Prefix + IntegerToString(id); }

bool IsSeen(string name, string &arr[])
{
   for(int i = 0; i < ArraySize(arr); i++) if(arr[i] == name) return true;
   return false;
}

double CurrentBid()
{
   MqlTick tk;
   if(SymbolInfoTick(_Symbol, tk)) return tk.bid;
   return iClose(_Symbol, _Period, 0);
}

// "TITLE | UP <bid to adjusted high>  DN <bid down to adjusted low>"
string BuildLabel(string title, double bid, double adjHi, double adjLo, int digits)
{
   if(bid <= 0) return title;
   string s = "UP " + DoubleToString(adjHi - bid, digits) + "  DN " + DoubleToString(bid - adjLo, digits);
   if(title != "") s = title + " | " + s;
   return s;
}

void DeleteAllMirrorObjects()
{
   string all[];
   int total = ObjectsTotal(0, -1, -1);
   for(int i = 0; i < total; i++)
   {
      string nm = ObjectName(i);
      if(StringFind(nm, Prefix) == 0)
      {
         ArrayResize(all, ArraySize(all) + 1);
         all[ArraySize(all) - 1] = nm;
      }
   }
   for(int i = 0; i < ArraySize(all); i++) ObjectDelete(0, all[i]);
}

void SyncBoxes()
{
   string wantedSym = (InpMirrorSymbol != "") ? InpMirrorSymbol : _Symbol;
   int digits = (int)SymbolInfoInteger(_Symbol, SYMBOL_DIGITS);
   double point = SymbolInfoDouble(_Symbol, SYMBOL_POINT);
   double bid = CurrentBid();
   int ps = PeriodSeconds();
   if(ps <= 0) ps = 60;
   datetime nowT = TimeCurrent();

   string seen[];
   bool changed = false;

   int h = FileOpen(InpFileName, FILE_READ | FILE_COMMON | FILE_TXT | FILE_ANSI);
   if(h != INVALID_HANDLE)
   {
      while(!FileIsEnding(h))
      {
         string line = FileReadString(h);
         while(StringLen(line) > 0)
         {
            string last = StringSubstr(line, StringLen(line) - 1);
            if(last == "\r" || last == " " || last == "\t") line = StringSubstr(line, 0, StringLen(line) - 1);
            else break;
         }
         if(StringLen(line) == 0) continue;
         string parts[];
         int np = StringSplit(line, '|', parts);
         if(np < 9 || parts[0] != "MBOX") continue;
         if(parts[2] != wantedSym) continue;

         long id = StringToInteger(parts[1]);
         double hi = StringToDouble(parts[5]) + InpUpPriceChange;    // up price change applied here
         double lo = StringToDouble(parts[6]) - InpDownPriceChange;  // down price change applied here
         if(hi < lo) { double tmp = hi; hi = lo; lo = tmp; }
         if(hi == lo) hi = lo + point;
         datetime t1 = (datetime)StringToInteger(parts[3]);
         datetime t2 = (datetime)StringToInteger(parts[4]);
         if(parts[7] == "1") t1 = nowT - 1000 * ps;                  // extend left
         if(parts[8] == "1") t2 = nowT + 1000 * ps;                  // extend right
         if(t2 <= t1) t2 = t1 + ps;
         string title = (np > 9) ? parts[9] : "";

         string name = RectName(id);
         ArrayResize(seen, ArraySize(seen) + 1);
         seen[ArraySize(seen) - 1] = name;

         if(ObjectFind(0, name) < 0) ObjectCreate(0, name, OBJ_RECTANGLE, 0, t1, hi, t2, lo);
         ObjectSetInteger(0, name, OBJPROP_TIME1, (long)t1);
         ObjectSetInteger(0, name, OBJPROP_TIME2, (long)t2);
         ObjectSetDouble(0, name, OBJPROP_PRICE1, hi);
         ObjectSetDouble(0, name, OBJPROP_PRICE2, lo);
         ObjectSetInteger(0, name, OBJPROP_COLOR, InpBoxColor);
         ObjectSetInteger(0, name, OBJPROP_STYLE, STYLE_SOLID);
         ObjectSetInteger(0, name, OBJPROP_WIDTH, 1);
         ObjectSetInteger(0, name, OBJPROP_FILL, 0);
         ObjectSetInteger(0, name, OBJPROP_BACK, 0);
         ObjectSetInteger(0, name, OBJPROP_SELECTABLE, 0);
         ObjectSetInteger(0, name, OBJPROP_HIDDEN, 1);

         string lname = name + "_L";
         if(InpShowLabel)
         {
            if(ObjectFind(0, lname) < 0) ObjectCreate(0, lname, OBJ_TEXT, 0, t1, hi);
            ObjectSetInteger(0, lname, OBJPROP_TIME, (long)t1);
            ObjectSetDouble(0, lname, OBJPROP_PRICE, hi);
            ObjectSetString(0, lname, OBJPROP_TEXT, BuildLabel(title, bid, hi, lo, digits));
            ObjectSetString(0, lname, OBJPROP_FONT, "Consolas");
            ObjectSetInteger(0, lname, OBJPROP_FONTSIZE, 9);
            ObjectSetInteger(0, lname, OBJPROP_COLOR, InpLabelColor);
            ObjectSetInteger(0, lname, OBJPROP_ANCHOR, OBJ_ANCHOR_LEFT_UPPER);
            ObjectSetInteger(0, lname, OBJPROP_SELECTABLE, 0);
            ObjectSetInteger(0, lname, OBJPROP_HIDDEN, 1);
            ObjectSetInteger(0, lname, OBJPROP_BACK, 0);
         }
         else if(ObjectFind(0, lname) >= 0) ObjectDelete(0, lname);
         changed = true;
      }
      FileClose(h);
   }

   // hide mirrors whose box left the file (hidden in the app)
   string all[];
   int total = ObjectsTotal(0, -1, -1);
   for(int i = 0; i < total; i++)
   {
      string nm = ObjectName(i);
      if(StringFind(nm, Prefix) == 0)
      {
         ArrayResize(all, ArraySize(all) + 1);
         all[ArraySize(all) - 1] = nm;
      }
   }
   for(int i = 0; i < ArraySize(all); i++)
   {
      string nm = all[i];
      if(StringLen(nm) >= 2 && StringSubstr(nm, StringLen(nm) - 2) == "_L") continue;  // labels go with their box
      if(!IsSeen(nm, seen))
      {
         ObjectDelete(0, nm);
         ObjectDelete(0, nm + "_L");
         changed = true;
      }
   }
   if(changed) ChartRedraw(0);
}

int OnInit()
{
   if(InpTimerMs < 50) InpTimerMs = 50;
   EventSetMillisecondTimer(InpTimerMs);
   SyncBoxes();
   return INIT_SUCCEEDED;
}

void OnDeinit(const int reason)
{
   EventKillTimer();
   DeleteAllMirrorObjects();
   ChartRedraw(0);
}

void OnTimer()
{
   SyncBoxes();
}
//+------------------------------------------------------------------+
