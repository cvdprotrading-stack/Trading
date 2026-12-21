// MT5 Chart - standalone Windows app (no Python, no third-party libraries).
// Candles come from ChartFeed.mq5 over a local TCP socket (127.0.0.1:9090).
// Left: drawing toolbar. Right: Object Tree. Drawings are saved per symbol.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;

struct Bar { public long T; public double O, H, L, C, V; }

static class Cfg
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly string P = Path.Combine(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MT5Chart"), "settings.txt");
    static Dictionary<string, string> d;

    static void Load()
    {
        d = new Dictionary<string, string>();
        try
        {
            if (File.Exists(P))
                foreach (string l in File.ReadAllLines(P)) { int i = l.IndexOf('='); if (i > 0) d[l.Substring(0, i)] = l.Substring(i + 1); }
        }
        catch { }
    }

    public static string Get(string k, string def)
    {
        if (d == null) Load();
        string v;
        return d.TryGetValue(k, out v) ? v : def;
    }

    public static void Set(string k, string v)
    {
        if (d == null) Load();
        d[k] = v;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(P));
            List<string> l = new List<string>();
            foreach (KeyValuePair<string, string> kv in d) l.Add(kv.Key + "=" + kv.Value);
            File.WriteAllLines(P, l.ToArray());
        }
        catch { }
    }

    public static Color GetColor(string k, Color def)
    {
        int a;
        string v = Get(k, null);
        return v != null && int.TryParse(v, NumberStyles.Integer, Inv, out a) ? Color.FromArgb(a) : def;
    }
}

class TzItem
{
    public string Key, Text;
    public TimeZoneInfo Tz;
    public override string ToString() { return Text; }
}

class Drawing
{
    public string Kind, Sym, Text = "", Title = "";
    public double T1, P1, T2, P2;
    public Color Col = Color.FromArgb(41, 98, 255);
    public Color FillCol = Color.FromArgb(40, 41, 98, 255), TextCol = Color.FromArgb(209, 212, 220);
    static int counter;
    public int Id = System.Threading.Interlocked.Increment(ref counter);
    public Bar[] ProfBars;                               // lower-timeframe bars sent by the EA for this range
    public string ProfSym;
    public double ProfS, ProfE, ReqS, ReqE;
    public int ProfTf;
    public int Rows = 24, WidthPct = 70;                 // volume profile settings
    public bool Right;                                   // histogram on the right side of the range
    public Color UpCol = Color.FromArgb(150, 41, 98, 255), DnCol = Color.FromArgb(150, 251, 192, 45);
    public bool Hidden, Locked, ExtL, ExtR;              // ExtL / ExtR: box extends to the left / right
    public bool IsAlertBox, BoxAlert;                    // 'Create Box' tool: box with a break-out alert
    public bool Glow, Armed = true;                      // glow = alert fired (until acknowledged); armed = may fire again
    public int PrevIn = -1;                              // was price inside the box on the previous tick (-1 unknown)
    public bool PossibleNow;                             // could this alert box still break at the live bar?
    public double FiredBarT;
    public bool TwoPoint { get { return Kind == "trend" || Kind == "ray" || Kind == "rect" || Kind == "fib" || Kind == "vp"; } }
    public string Name
    {
        get
        {
            if (IsAlertBox) return (Title.Length > 0 ? Title : "Alert Box") + (BoxAlert ? "  (alerts on)" : "");
            if (Kind != "text" && Title.Length > 0) return Title;
            switch (Kind)
            {
                case "trend": return "Trend Line";
                case "ray": return "Ray";
                case "hline": return "Horizontal Line";
                case "vline": return "Vertical Line";
                case "rect": return "Rectangle";
                case "fib": return "Fib Retracement";
                case "vp": return "Fixed Range Volume Profile";
                default: return "Text: " + Text;
            }
        }
    }
}

class VProfile
{
    public int R, Poc, VaLo, VaHi, SrcTf;
    public double Lo, Hi, RowH, Max;
    public double RowLo(int r) { return Lo + r * RowH; }
    public double RowHi(int r) { return Math.Min(Hi, Lo + (r + 1) * RowH); }
    public double[] Up, Dn, Tot;
}

class ChartView : Control
{
    public readonly List<Bar> Bars = new List<Bar>();
    public List<Drawing> Draw = new List<Drawing>();
    public Drawing Sel;
    public string Tool = "cursor", Sym = "";
    public double Bid, Ask, YLo, YHi;
    public int Digits = 5, TfSec = 60, VisBars = 120, Offset = 0, BrokerOffset;
    public bool Magnet, AutoY = true, Dirty, ShowGrid = true, OffsetKnown;
    public TimeZoneInfo Tz;                      // null = show broker (server) time
    public event Action Changed, ToolChanged;
    public event Action<string> Notify;           // raised when an alert box fires
    public bool PossibleOnly;                     // 'Possible breaks' option in the Object Tree
    public event Action<string> SendCmd;
    public double TickSize;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly Color UpC = Color.FromArgb(38, 166, 154), DownC = Color.FromArgb(239, 83, 80);
    static readonly string[] CKeys = { "bg", "upBody", "downBody", "upBorder", "downBorder", "upWick", "downWick" };
    static readonly string[] CNames = { "Background", "Body - up", "Body - down", "Border - up", "Border - down", "Wick - up", "Wick - down" };
    static readonly Color[] CDef = { Color.FromArgb(19, 23, 34), UpC, DownC, UpC, DownC, UpC, DownC };
    static readonly double[] FibLv = { 0, 0.236, 0.382, 0.5, 0.618, 0.786, 1 };
    public Color[] Cols = new Color[7];
    Pen gridPen, crossPen, bidPen, askPen, upBorderPen, downBorderPen, upWickPen, downWickPen;
    SolidBrush upBrush, downBrush, txt;
    readonly Font font = new Font("Segoe UI", 8.5f), textFont = new Font("Segoe UI", 10f);
    const int AxisW = 72, AxisH = 22;

    Point mouse = new Point(-1, -1), downPt;
    int dragMode, dragOff;                      // 0 none, 1 pan, 2 move, 3/4 handle, 5 price-axis scale
    bool creating, pushed;
    Drawing cur;
    double oI1, oI2, oP1, oP2, dYLo, dYHi;
    double fSlot, fLo, fHi; int fFirst, fPw, fPh;
    readonly List<string> undo = new List<string>();
    static readonly string SavePath = Path.Combine(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MT5Chart"), "drawings.txt");

    public ChartView()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Cross;
        for (int i = 0; i < Cols.Length; i++) Cols[i] = Cfg.GetColor(CKeys[i], CDef[i]);
        ShowGrid = Cfg.Get("grid", "1") == "1";
        PossibleOnly = Cfg.Get("possible", "0") == "1";
        ApplyColors();
        System.Windows.Forms.Timer glowTimer = new System.Windows.Forms.Timer();      // repaint while an alert box is glowing
        glowTimer.Interval = 60;
        glowTimer.Tick += delegate { foreach (Drawing gd in Draw) if (gd.Glow) { Invalidate(); break; } };
        glowTimer.Start();
        try
        {
            if (File.Exists(SavePath))
                foreach (string l in File.ReadAllLines(SavePath)) { Drawing d = Des(l.Trim()); if (d != null) Draw.Add(d); }
        }
        catch { }
    }

    // ---------- appearance ----------
    void ApplyColors()
    {
        Color bg = Cols[0];
        bool light = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) > 140;
        Color tc = light ? Color.FromArgb(50, 55, 70) : Color.FromArgb(209, 212, 220);
        gridPen = new Pen(light ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255));
        crossPen = new Pen(Color.FromArgb(140, 150, 150, 150));
        bidPen = new Pen(tc); bidPen.DashStyle = DashStyle.Dash;
        askPen = new Pen(DownC); askPen.DashStyle = DashStyle.Dash;
        upBorderPen = new Pen(Cols[3]); downBorderPen = new Pen(Cols[4]);
        upWickPen = new Pen(Cols[5]); downWickPen = new Pen(Cols[6]);
        upBrush = new SolidBrush(Cols[1]); downBrush = new SolidBrush(Cols[2]);
        txt = new SolidBrush(tc);
    }

    void SetCol(int i, Color c)
    {
        Cols[i] = c;
        Cfg.Set(CKeys[i], c.ToArgb().ToString(Inv));
        ApplyColors();
        Invalidate();
    }

    static bool PickColor(Color start, out Color res)
    {
        using (ColorDialog cd = new ColorDialog())
        {
            cd.FullOpen = true;
            cd.Color = Color.FromArgb(255, start);
            if (cd.ShowDialog() == DialogResult.OK) { res = cd.Color; return true; }
        }
        res = start;
        return false;
    }

    void PickCol(int i) { Color c; if (PickColor(Cols[i], out c)) SetCol(i, c); }

    // ---------- persistence / undo ----------
    static string Ser(Drawing d)
    {
        return string.Join("|", new string[] { d.Kind, d.Sym, d.T1.ToString("R", Inv), d.P1.ToString("R", Inv),
            d.T2.ToString("R", Inv), d.P2.ToString("R", Inv), d.Col.ToArgb().ToString(Inv), d.Hidden ? "1" : "0",
            d.Locked ? "1" : "0", d.Text.Replace("|", "/").Replace("\n", " "),
            d.FillCol.ToArgb().ToString(Inv), d.TextCol.ToArgb().ToString(Inv), d.Title.Replace("|", "/").Replace("\n", " "),
            d.Rows.ToString(Inv), d.WidthPct.ToString(Inv), d.Right ? "1" : "0", d.UpCol.ToArgb().ToString(Inv), d.DnCol.ToArgb().ToString(Inv), d.ExtL ? "1" : "0", d.ExtR ? "1" : "0", d.IsAlertBox ? "1" : "0", d.BoxAlert ? "1" : "0" });
    }

    static Drawing Des(string s)
    {
        try
        {
            string[] p = s.Split('|');
            Drawing d = new Drawing();
            d.Kind = p[0]; d.Sym = p[1];
            d.T1 = double.Parse(p[2], Inv); d.P1 = double.Parse(p[3], Inv);
            d.T2 = double.Parse(p[4], Inv); d.P2 = double.Parse(p[5], Inv);
            d.Col = Color.FromArgb(int.Parse(p[6], Inv)); d.Hidden = p[7] == "1"; d.Locked = p[8] == "1"; d.Text = p[9];
            d.FillCol = Color.FromArgb(40, d.Col);
            if (p.Length > 12)
            {
                d.FillCol = Color.FromArgb(int.Parse(p[10], Inv)); d.TextCol = Color.FromArgb(int.Parse(p[11], Inv)); d.Title = p[12];
            }
            if (p.Length > 17)
            {
                d.Rows = int.Parse(p[13], Inv); d.WidthPct = int.Parse(p[14], Inv); d.Right = p[15] == "1";
                d.UpCol = Color.FromArgb(int.Parse(p[16], Inv)); d.DnCol = Color.FromArgb(int.Parse(p[17], Inv));
            }
            if (p.Length > 18) d.ExtL = p[18] == "1";
            if (p.Length > 19) d.ExtR = p[19] == "1";
            if (p.Length > 21) { d.IsAlertBox = p[20] == "1"; d.BoxAlert = p[21] == "1"; }
            return d;
        }
        catch { return null; }
    }

    string SerAll()
    {
        StringBuilder sb = new StringBuilder();
        foreach (Drawing d in Draw) sb.AppendLine(Ser(d));
        return sb.ToString();
    }

    public void Push() { if (undo.Count > 100) undo.RemoveAt(0); undo.Add(SerAll()); }
    void Pop() { if (undo.Count > 0) undo.RemoveAt(undo.Count - 1); }

    public void Commit()
    {
        RefreshPossible();
        try { Directory.CreateDirectory(Path.GetDirectoryName(SavePath)); File.WriteAllText(SavePath, SerAll()); } catch { }
        if (Changed != null) Changed();
        Invalidate();
    }

    public void Undo()
    {
        if (undo.Count == 0) return;
        CancelCreate();
        List<Drawing> l = new List<Drawing>();
        string snap = undo[undo.Count - 1];
        undo.RemoveAt(undo.Count - 1);
        foreach (string s in snap.Split('\n')) { Drawing d = Des(s.Trim()); if (d != null) l.Add(d); }
        Draw = l; Sel = null; Commit();
        RequestAllProfiles();
    }

    public void Remove(Drawing d) { Push(); Draw.Remove(d); if (Sel == d) Sel = null; Commit(); }
    public bool IsHidden(Drawing d)
    {
        if (d.Glow) return false;                                              // a fired box always stays visible
        if (PossibleOnly && d.IsAlertBox && d.BoxAlert) return !d.PossibleNow;  // 'Possible breaks' controls these boxes
        return d.Hidden;
    }

    public void Choose(Drawing d) { Sel = d; if (d != null) d.Glow = false; if (Changed != null) Changed(); Invalidate(); }

    public void Rename(Drawing d)
    {
        string s = Prompt("Rename", d.Kind == "text" ? d.Text : d.Title);
        if (s == null) return;
        Push();
        if (d.Kind == "text") { if (s.Length > 0) d.Text = s; } else d.Title = s.Replace("|", "/");
        Commit();
    }

    public void RemoveAll()
    {
        Push();
        Draw.RemoveAll(delegate(Drawing d) { return d.Sym == Sym; });
        Sel = null; Commit();
    }

    public void SetAllLocked(bool v) { Push(); foreach (Drawing d in Draw) if (d.Sym == Sym) d.Locked = v; Commit(); }
    public void SetAllHidden(bool v) { Push(); foreach (Drawing d in Draw) if (d.Sym == Sym) d.Hidden = v; Commit(); }

    public void SetTool(string t)
    {
        CancelCreate();
        Tool = t;
        if (ToolChanged != null) ToolChanged();
        Invalidate();
    }

    void CancelCreate()
    {
        if (creating && cur != null) { Draw.Remove(cur); Pop(); }
        creating = false; cur = null;
    }

    void Finish()
    {
        creating = false; Sel = cur; cur = null; Tool = "cursor";
        if (ToolChanged != null) ToolChanged();
        Commit();
        if (Sel != null) RequestProfile(Sel);
    }

    public bool OnKey(Keys k, bool ctrl, bool alt)
    {
        if ((k == Keys.Delete || k == Keys.Back) && Sel != null && !Sel.Locked) { Remove(Sel); return true; }
        if (k == Keys.Escape) { SetTool("cursor"); Choose(null); return true; }
        if (ctrl && k == Keys.Z) { Undo(); return true; }
        if (alt)
        {
            string t = k == Keys.T ? "trend" : k == Keys.H ? "hline" : k == Keys.V ? "vline" : k == Keys.R ? "rect" : k == Keys.F ? "fib" : k == Keys.P ? "vp" : null;
            if (t != null) { SetTool(t); return true; }
        }
        return false;
    }

    // ---------- coordinate helpers ----------
    static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

    double T2I(double t)
    {
        lock (Bars)
        {
            int n = Bars.Count;
            if (n == 0) return 0;
            if (t >= Bars[n - 1].T) return n - 1 + (t - Bars[n - 1].T) / TfSec;
            if (t <= Bars[0].T) return (t - Bars[0].T) / TfSec;
            int lo = 0, hi = n - 1;
            while (hi - lo > 1) { int mid = (lo + hi) / 2; if (Bars[mid].T <= t) lo = mid; else hi = mid; }
            return lo + (t - Bars[lo].T) / (double)(Bars[hi].T - Bars[lo].T);
        }
    }

    double I2T(double idx)
    {
        lock (Bars)
        {
            int n = Bars.Count;
            if (n == 0) return 0;
            if (idx >= n - 1) return Bars[n - 1].T + (idx - (n - 1)) * TfSec;
            if (idx <= 0) return Bars[0].T + idx * TfSec;
            int i = (int)Math.Floor(idx);
            return Bars[i].T + (idx - i) * (Bars[i + 1].T - Bars[i].T);
        }
    }

    float PX(double t) { return (float)((T2I(t) - fFirst) * fSlot + fSlot / 2); }
    float PY(double p) { return (float)(fPh - (p - fLo) / (fHi - fLo) * fPh); }
    double IdxAt(float x) { return (x - fSlot / 2) / fSlot + fFirst; }
    double PriceAt(float y) { return fLo + (fPh - y) / (double)fPh * (fHi - fLo); }

    void Snap(Point m, out double t, out double p)
    {
        double idx = IdxAt(m.X);
        p = PriceAt(m.Y);
        lock (Bars)
        {
            if (Magnet && Bars.Count > 0)
            {
                idx = Math.Max(0, Math.Min(Bars.Count - 1, Math.Round(idx)));
                Bar b = Bars[(int)idx];
                double best = b.O;
                foreach (double v in new double[] { b.H, b.L, b.C }) if (Math.Abs(v - p) < Math.Abs(best - p)) best = v;
                p = best;
            }
        }
        t = I2T(idx);
    }

    // bar timestamps are broker server time; convert to the chosen time zone for display
    string TimeStr(long t)
    {
        bool daily = TfSec >= 86400;
        DateTime dt = Epoch.AddSeconds(t);
        if (Tz != null && OffsetKnown && !daily)
        {
            try { dt = TimeZoneInfo.ConvertTimeFromUtc(Epoch.AddSeconds(t - BrokerOffset), Tz); } catch { }
        }
        return dt.ToString(daily ? "yyyy-MM-dd" : "MM-dd HH:mm", Inv);
    }

    // ---------- volume profile (TradingView method) ----------
    static string TfLabel(int sec)
    {
        switch (sec)
        {
            case 60: return "M1"; case 300: return "M5"; case 900: return "M15"; case 1800: return "M30";
            case 3600: return "H1"; case 14400: return "H4"; case 86400: return "D1";
            default: return sec + "s";
        }
    }

    // snapped time span of the profile: from the bar holding point 1 to the end of the bar holding point 2
    void Span(Drawing d, out double s, out double e)
    {
        double ta = Math.Min(d.T1, d.T2), tb = Math.Max(d.T1, d.T2);
        s = ta; e = tb;
        lock (Bars)
        {
            int n = Bars.Count;
            if (n == 0) return;
            double ia = T2I(ta), ib = T2I(tb);
            if (ia >= 0) s = Bars[Math.Min(n - 1, (int)Math.Floor(ia))].T;
            if (ib < 0) e = tb;
            else if (ib <= n - 1) e = Bars[(int)Math.Floor(ib)].T + TfSec - 1;
            else e = Math.Max(tb, Bars[n - 1].T + TfSec - 1);
        }
    }

    // ask the EA for the lower-timeframe candles of this range
    public void RequestProfile(Drawing d)
    {
        if (d.Kind != "vp" || d.Sym != Sym || SendCmd == null || Sym.Length == 0) return;
        double s, e;
        Span(d, out s, out e);
        d.ReqS = s; d.ReqE = e;
        SendCmd(string.Format(Inv, "PROF|{0}|{1}|{2}|{3:F0}|{4:F0}", d.Id, Sym, TfSec, s, e));
    }

    public void RequestAllProfiles() { foreach (Drawing d in Draw) RequestProfile(d); }

    public void RefreshLive()          // profiles that reach the newest candle keep updating
    {
        double last;
        lock (Bars) { if (Bars.Count == 0) return; last = Bars[Bars.Count - 1].T; }
        foreach (Drawing d in Draw)
            if (d.Kind == "vp" && !d.Hidden && Math.Max(d.T1, d.T2) >= last) RequestProfile(d);
    }

    VProfile Profile(Drawing d)
    {
        double ss, ee;
        Span(d, out ss, out ee);
        Bar[] arr = d.ProfBars;
        bool ext = arr != null && arr.Length > 0 && d.ProfSym == Sym && Math.Abs(d.ProfS - ss) < 1 && Math.Abs(d.ProfE - ee) < 1;
        if (!ext)                      // fallback: candles of the chart timeframe
        {
            List<Bar> l = new List<Bar>();
            lock (Bars) { foreach (Bar b in Bars) if (b.T + TfSec > ss && b.T <= ee) l.Add(b); }
            arr = l.ToArray();
        }
        if (arr.Length == 0) return null;

        double lo = double.MaxValue, hi = double.MinValue;
        foreach (Bar b in arr) { if (b.L < lo) lo = b.L; if (b.H > hi) hi = b.H; }

        int R; double rowH;
        if (TickSize > 0)              // rows are whole ticks; choose the row height giving a row count closest to the setting
        {
            double totTicks = Math.Round((hi - lo) / TickSize);
            if (totTicks < 1) return null;
            hi = lo + totTicks * TickSize;
            double raw = totTicks / Math.Max(1, d.Rows);
            int f = Math.Max(1, (int)Math.Floor(raw)), c = Math.Max(1, (int)Math.Ceiling(raw));
            int rf = (int)Math.Ceiling(totTicks / f), rc = (int)Math.Ceiling(totTicks / c);
            int tpr = Math.Abs(rf - d.Rows) <= Math.Abs(rc - d.Rows) ? f : c;
            R = (int)Math.Ceiling(totTicks / tpr);
            rowH = tpr * TickSize;
        }
        else { R = Math.Max(4, d.Rows); rowH = (hi - lo) / R; }
        if (rowH <= 0 || R < 1) return null;

        VProfile p = new VProfile();
        p.R = R; p.Lo = lo; p.Hi = hi; p.RowH = rowH; p.SrcTf = ext ? d.ProfTf : TfSec;
        p.Up = new double[R]; p.Dn = new double[R]; p.Tot = new double[R];
        foreach (Bar b in arr)         // spread each candle's volume over the rows it covers; up if close >= open
        {
            int r1 = Math.Max(0, Math.Min(R - 1, (int)Math.Floor((b.L - lo) / rowH + 1e-9)));
            int r2 = Math.Max(r1, Math.Min(R - 1, (int)Math.Ceiling((b.H - lo) / rowH - 1e-9) - 1));
            double span = b.H - b.L;
            for (int r = r1; r <= r2; r++)
            {
                double rl = lo + r * rowH, rh = Math.Min(hi, rl + rowH);
                double w = (r1 == r2 || span <= 0) ? 1.0 : Math.Max(0, (Math.Min(b.H, rh) - Math.Max(b.L, rl)) / span);
                if (b.C >= b.O) p.Up[r] += b.V * w; else p.Dn[r] += b.V * w;
            }
        }
        double total = 0;
        for (int r = 0; r < R; r++)
        {
            p.Tot[r] = p.Up[r] + p.Dn[r];
            total += p.Tot[r];
            if (p.Tot[r] > p.Max) { p.Max = p.Tot[r]; p.Poc = r; }
        }
        if (p.Max <= 0) return null;

        // value area: start at the POC; repeatedly add the pair of rows (above or below) with more volume until 70%
        double acc = p.Tot[p.Poc];
        int lw = p.Poc, up = p.Poc;
        while (acc < total * 0.7 && (lw > 0 || up < R - 1))
        {
            double above = (up + 1 < R ? p.Tot[up + 1] : 0) + (up + 2 < R ? p.Tot[up + 2] : 0);
            double below = (lw - 1 >= 0 ? p.Tot[lw - 1] : 0) + (lw - 2 >= 0 ? p.Tot[lw - 2] : 0);
            bool goUp = up >= R - 1 ? false : (lw <= 0 ? true : above >= below);
            if (goUp) { for (int k = 0; k < 2 && up < R - 1; k++) { up++; acc += p.Tot[up]; } }
            else { for (int k = 0; k < 2 && lw > 0; k++) { lw--; acc += p.Tot[lw]; } }
        }
        p.VaLo = lw; p.VaHi = up;
        return p;
    }

    // ---------- hit testing ----------
    static double SegDist(PointF m, PointF a, PointF b, bool ray)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        if (l2 < 1e-6) return Math.Sqrt((m.X - a.X) * (m.X - a.X) + (m.Y - a.Y) * (m.Y - a.Y));
        double t = ((m.X - a.X) * dx + (m.Y - a.Y) * dy) / l2;
        if (t < 0) t = 0;
        if (!ray && t > 1) t = 1;
        double px = a.X + t * dx, py = a.Y + t * dy;
        return Math.Sqrt((m.X - px) * (m.X - px) + (m.Y - py) * (m.Y - py));
    }

    static RectangleF Norm(PointF a, PointF b)
    {
        return new RectangleF(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
    }

    bool Hit(Drawing d, PointF m)
    {
        PointF a = new PointF(PX(d.T1), PY(d.P1)), b = new PointF(PX(d.T2), PY(d.P2));
        switch (d.Kind)
        {
            case "trend": return SegDist(m, a, b, false) <= 6;
            case "ray": return SegDist(m, a, b, true) <= 6;
            case "hline": return Math.Abs(m.Y - a.Y) <= 6;
            case "vline": return Math.Abs(m.X - a.X) <= 6;
            case "text": return m.X >= a.X - 3 && m.X <= a.X + 8 * d.Text.Length + 6 && m.Y >= a.Y - 4 && m.Y <= a.Y + 22;
            case "vp":
                {
                    float x1 = Math.Min(a.X, b.X), x2 = Math.Max(a.X, b.X);
                    VProfile vp = Profile(d);
                    float yT = vp != null ? PY(vp.Hi) : 0, yB = vp != null ? PY(vp.Lo) : fPh;
                    if (m.Y < yT - 6 || m.Y > yB + 6) return false;
                    if (Math.Abs(m.X - x1) <= 6 || Math.Abs(m.X - x2) <= 6) return true;
                    float mw = (x2 - x1) * d.WidthPct / 100f;
                    return d.Right ? (m.X >= x2 - mw && m.X <= x2) : (m.X >= x1 && m.X <= x1 + mw);
                }
            default: { RectangleF r = Norm(a, b); if (d.Kind == "rect" && (d.ExtL || d.ExtR)) { float l = d.ExtL ? -10000f : r.X, rt = d.ExtR ? 10000f : r.Right; r.X = l; r.Width = rt - l; } r.Inflate(5, 5); return r.Contains(m); }
        }
    }

    Drawing HitAny(Point m)
    {
        if (fSlot <= 0 || m.X >= fPw) return null;
        for (int i = Draw.Count - 1; i >= 0; i--)
        {
            Drawing d = Draw[i];
            if (!IsHidden(d) && d.Sym == Sym && Hit(d, m)) return d;
        }
        return null;
    }

    static double Dist(Point m, float x, float y) { return Math.Sqrt((m.X - x) * (m.X - x) + (m.Y - y) * (m.Y - y)); }

    // ---------- painting ----------
    void DrawTag(Graphics g, float y, string text, Color back, int pw)
    {
        using (SolidBrush sb = new SolidBrush(back)) g.FillRectangle(sb, pw, y - 8, AxisW, 16);
        g.DrawString(text, font, Brushes.White, pw + 3, y - 8);
    }

    void PaintDrawings(Graphics g, int pw, int bottom)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        string fmt = "F" + Digits;
        foreach (Drawing d in Draw)
        {
            if (IsHidden(d) || d.Sym != Sym) continue;
            PointF a = new PointF(PX(d.T1), PY(d.P1)), b = new PointF(PX(d.T2), PY(d.P2));
            using (Pen pen = new Pen(d.Col, d == Sel ? 2.2f : 1.5f))
            using (SolidBrush br = new SolidBrush(d.Col))
            {
                switch (d.Kind)
                {
                    case "trend": g.DrawLine(pen, a, b); break;
                    case "ray":
                        {
                            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
                            PointF e = len < 1e-3 ? b : new PointF((float)(a.X + dx / len * 5000), (float)(a.Y + dy / len * 5000));
                            g.DrawLine(pen, a, e);
                            break;
                        }
                    case "hline": g.DrawLine(pen, 0, a.Y, pw, a.Y); break;
                    case "vline": g.DrawLine(pen, a.X, 0, a.X, bottom); break;
                    case "text": g.DrawString(d.Text, textFont, br, a.X, a.Y); break;
                    case "rect":
                        {
                            RectangleF r = Norm(a, b);
                            if (d.ExtL || d.ExtR)
                            {
                                float l = d.ExtL ? -10000f : r.X, rt = d.ExtR ? 10000f : r.Right;
                                r = new RectangleF(l, r.Y, rt - l, r.Height);
                            }
                            using (SolidBrush f = new SolidBrush(d.FillCol)) g.FillRectangle(f, r.X, r.Y, r.Width, r.Height);
                            if (d.ExtL || d.ExtR)    // no edge on an extended side
                            {
                                g.DrawLine(pen, r.X, r.Y, r.Right, r.Y); g.DrawLine(pen, r.X, r.Bottom, r.Right, r.Bottom);
                                if (!d.ExtL) g.DrawLine(pen, r.X, r.Y, r.X, r.Bottom);
                                if (!d.ExtR) g.DrawLine(pen, r.Right, r.Y, r.Right, r.Bottom);
                            }
                            else g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                            if (d.Title.Length > 0)
                                using (SolidBrush tb = new SolidBrush(d.TextCol)) g.DrawString(d.Title, textFont, tb, d.ExtL ? 5f : r.X + 5, r.Y + 3);
                            if (d.IsAlertBox)
                                TextRenderer.DrawText(g, d.BoxAlert ? "ALERT ON" : "ALERT OFF", font, new Point((int)(d.ExtL ? 5f : r.X + 5), (int)r.Y + (d.Title.Length > 0 ? 21 : 4)),
                                    d.BoxAlert ? Color.FromArgb(255, 183, 77) : Color.FromArgb(120, 123, 134));
                            if (d.Glow) GlowFrame(g, r, d.ExtL, d.ExtR);
                            break;
                        }
                    case "vp":
                        {
                            float x1 = Math.Min(a.X, b.X), x2 = Math.Max(a.X, b.X);
                            VProfile vp = Profile(d);
                            if (vp == null) { g.DrawLine(pen, x1, 0, x1, bottom); g.DrawLine(pen, x2, 0, x2, bottom); break; }
                            float maxW = (x2 - x1) * d.WidthPct / 100f;
                            float yTop = PY(vp.Hi), yBot = PY(vp.Lo);
                            float vaT = PY(vp.RowHi(vp.VaHi)), vaB = PY(vp.RowLo(vp.VaLo));
                            using (SolidBrush vb = new SolidBrush(Color.FromArgb(22, d.UpCol.R, d.UpCol.G, d.UpCol.B)))
                                g.FillRectangle(vb, x1, vaT, x2 - x1, vaB - vaT);
                            using (SolidBrush inUp = new SolidBrush(d.UpCol), inDn = new SolidBrush(d.DnCol),
                                outUp = new SolidBrush(Color.FromArgb(d.UpCol.A / 2, d.UpCol)), outDn = new SolidBrush(Color.FromArgb(d.DnCol.A / 2, d.DnCol)))
                            {
                                for (int r = 0; r < vp.R; r++)
                                {
                                    float yt = PY(vp.RowHi(r)), yb = PY(vp.RowLo(r)), h = Math.Max(1f, yb - yt - 1);
                                    bool inVa = r >= vp.VaLo && r <= vp.VaHi;
                                    float upW = (float)(vp.Up[r] / vp.Max * maxW), dnW = (float)(vp.Dn[r] / vp.Max * maxW);
                                    float ux = d.Right ? x2 - upW : x1, dx = d.Right ? x2 - upW - dnW : x1 + upW;
                                    g.FillRectangle(inVa ? inUp : outUp, ux, yt, upW, h);
                                    g.FillRectangle(inVa ? inDn : outDn, dx, yt, dnW, h);
                                }
                            }
                            float yPoc = PY((vp.RowLo(vp.Poc) + vp.RowHi(vp.Poc)) / 2);
                            using (Pen poc = new Pen(Color.FromArgb(239, 83, 80), 1.5f)) g.DrawLine(poc, x1, yPoc, x2, yPoc);
                            using (Pen va = new Pen(Color.FromArgb(170, d.UpCol.R, d.UpCol.G, d.UpCol.B)))
                            {
                                g.DrawLine(va, x1, vaT, x2, vaT); g.DrawLine(va, x1, vaB, x2, vaB);
                            }
                            using (Pen edge = new Pen(Color.FromArgb(130, d.Col)))
                            {
                                edge.DashStyle = DashStyle.Dash;
                                g.DrawLine(edge, x1, yTop, x1, yBot); g.DrawLine(edge, x2, yTop, x2, yBot);
                            }
                            g.DrawString(TfLabel(vp.SrcTf) + " data", font, txt, x1 + 4, yTop - 16);
                            break;
                        }
                    case "fib":
                        {
                            float x1 = Math.Min(a.X, b.X), x2 = Math.Max(a.X, b.X);
                            using (Pen dash = new Pen(Color.FromArgb(150, d.Col))) { dash.DashStyle = DashStyle.Dash; g.DrawLine(dash, a, b); }
                            for (int k = 0; k < FibLv.Length; k++)
                            {
                                double price = d.P2 + (d.P1 - d.P2) * FibLv[k];
                                float y = PY(price);
                                if (k > 0)
                                {
                                    float yPrev = PY(d.P2 + (d.P1 - d.P2) * FibLv[k - 1]);
                                    using (SolidBrush f = new SolidBrush(Color.FromArgb(k % 2 == 0 ? 14 : 28, d.Col)))
                                        g.FillRectangle(f, x1, Math.Min(y, yPrev), x2 - x1, Math.Abs(y - yPrev));
                                }
                                g.DrawLine(pen, x1, y, x2, y);
                                g.DrawString(string.Format(Inv, "{0} ({1})", FibLv[k], price.ToString(fmt, Inv)), font, br, x1 + 4, y - 15);
                            }
                            break;
                        }
                }
                if (d == Sel && d.TwoPoint && !d.Locked)
                    foreach (PointF h in new PointF[] { a, b })
                    {
                        g.FillEllipse(Brushes.White, h.X - 4.5f, h.Y - 4.5f, 9, 9);
                        g.DrawEllipse(pen, h.X - 4.5f, h.Y - 4.5f, 9, 9);
                    }
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Cols[0]);
        int W = Width, H = Height;
        int pw = W - AxisW, ph = H - AxisH;
        fPw = pw; fPh = ph;
        lock (Bars)
        {
            int n = Bars.Count;
            if (n == 0 || pw < 60 || ph < 40)
            {
                g.DrawString("Waiting for data from the MT5 EA...", font, txt, 10, 10);
                return;
            }
            double slot = (double)pw / VisBars;
            int first = n + 5 - VisBars - Offset;
            int i0 = Math.Max(0, first), i1 = Math.Min(n - 1, first + VisBars - 1);
            if (i1 < i0) return;

            double dlo = double.MaxValue, dhi = double.MinValue;
            for (int i = i0; i <= i1; i++)
            {
                Bar b = Bars[i];
                if (b.L < dlo) dlo = b.L;
                if (b.H > dhi) dhi = b.H;
            }
            double lo, hi;
            if (AutoY)
            {
                double pad = (dhi - dlo) * 0.08;
                if (pad <= 0) pad = Math.Abs(dhi) * 0.001 + 1e-9;
                lo = dlo - pad; hi = dhi + pad; YLo = lo; YHi = hi;
            }
            else { lo = YLo; hi = YHi; }
            if (hi - lo < 1e-12) hi = lo + 1e-6;
            fSlot = slot; fFirst = first; fLo = lo; fHi = hi;
            double loF = lo, hiF = hi;
            Func<double, float> Y = p => (float)(ph - (p - loF) / (hiF - loF) * ph);
            Func<int, float> X = k => (float)((k - first) * slot + slot / 2);
            string fmt = "F" + Digits;

            double raw = (hi - lo) / 6, mag = Math.Pow(10, Math.Floor(Math.Log10(raw))), m = raw / mag;
            double step = (m < 1.5 ? 1 : (m < 3.5 ? 2 : (m < 7.5 ? 5 : 10))) * mag;
            int every = Math.Max(1, (int)(110 / slot));

            g.SetClip(new Rectangle(0, 0, pw, ph));
            if (ShowGrid)
            {
                for (double p = Math.Ceiling(lo / step) * step; p < hi; p += step) { float y = Y(p); g.DrawLine(gridPen, 0, y, pw, y); }
                for (int i = i0; i <= i1; i++) if (i % every == 0) { float x = X(i); g.DrawLine(gridPen, x, 0, x, ph); }
            }

            float bw = Math.Max(1f, (float)(slot * 0.7));
            for (int i = i0; i <= i1; i++)
            {
                Bar b = Bars[i];
                bool up = b.C >= b.O;
                float x = X(i), yo = Y(b.O), yc = Y(b.C);
                float top = Math.Min(yo, yc), hgt = Math.Max(1f, Math.Abs(yo - yc));
                g.DrawLine(up ? upWickPen : downWickPen, x, Y(b.H), x, Y(b.L));
                g.FillRectangle(up ? upBrush : downBrush, x - bw / 2, top, bw, hgt);
                if (bw >= 3f) g.DrawRectangle(up ? upBorderPen : downBorderPen, x - bw / 2, top, bw, hgt);
            }

            PaintDrawings(g, pw, ph);
            g.SmoothingMode = SmoothingMode.Default;
            g.ResetClip();

            // axes
            for (double p = Math.Ceiling(lo / step) * step; p < hi; p += step)
                g.DrawString(p.ToString(fmt, Inv), font, txt, pw + 4, Y(p) - 8);
            for (int i = i0; i <= i1; i++)
                if (i % every == 0) g.DrawString(TimeStr(Bars[i].T), font, txt, X(i) - 35, H - AxisH + 4);

            if (Bid > lo && Bid < hi) { float y = Y(Bid); g.DrawLine(bidPen, 0, y, pw, y); DrawTag(g, y, Bid.ToString(fmt, Inv), Color.FromArgb(70, 75, 90), pw); }
            if (Ask > lo && Ask < hi) { float y = Y(Ask); g.DrawLine(askPen, 0, y, pw, y); DrawTag(g, y, Ask.ToString(fmt, Inv), Color.FromArgb(160, 50, 50), pw); }
            foreach (Drawing d in Draw)
                if (!d.Hidden && d.Sym == Sym && d.Kind == "hline" && d.P1 > lo && d.P1 < hi) DrawTag(g, Y(d.P1), d.P1.ToString(fmt, Inv), d.Col, pw);

            // auto-scale button (bottom-right corner)
            using (SolidBrush ab = new SolidBrush(AutoY ? Color.FromArgb(41, 98, 255) : Color.FromArgb(50, 55, 70)))
                g.FillRectangle(ab, pw + 2, H - AxisH + 2, AxisW - 4, AxisH - 4);
            g.DrawString("Auto", font, Brushes.White, pw + 20, H - AxisH + 4);

            if (Tool == "boxstart")          // highlight the candle under the mouse + a hint
            {
                if (mouse.X >= 0 && mouse.X < pw)
                {
                    int bi = Math.Max(0, Math.Min(n - 1, first + (int)(mouse.X / slot)));
                    using (SolidBrush bb = new SolidBrush(Color.FromArgb(55, 255, 171, 64))) g.FillRectangle(bb, X(bi) - (float)slot / 2, 0, (float)slot, ph);
                }
                string hint = "Click the start candle for the box   (Esc to cancel)";
                Size hs = TextRenderer.MeasureText(hint, font);
                Rectangle hr = new Rectangle(pw / 2 - hs.Width / 2 - 12, 8, hs.Width + 24, 28);
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(225, 255, 152, 0))) g.FillRectangle(hb, hr);
                TextRenderer.DrawText(g, hint, font, hr, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            // crosshair + OHLC readout
            if (dragMode != 1 && mouse.X >= 0 && mouse.X < pw && mouse.Y >= 0 && mouse.Y < ph)
            {
                g.DrawLine(crossPen, mouse.X, 0, mouse.X, ph);
                g.DrawLine(crossPen, 0, mouse.Y, pw, mouse.Y);
                DrawTag(g, mouse.Y, PriceAt(mouse.Y).ToString(fmt, Inv), Color.FromArgb(70, 75, 90), pw);
                int idx = first + (int)(mouse.X / slot);
                if (idx >= 0 && idx < n)
                {
                    Bar b = Bars[idx];
                    g.DrawString(string.Format(Inv, "{0}  {1}   O {2}  H {3}  L {4}  C {5}", Sym, TimeStr(b.T),
                        b.O.ToString(fmt, Inv), b.H.ToString(fmt, Inv), b.L.ToString(fmt, Inv), b.C.ToString(fmt, Inv)),
                        font, txt, 8, 6);
                }
            }
        }
    }

    // ---------- Create Box: a box with a break-out alert ----------
    static bool TryNum(string s, out double v) { return double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, Inv, out v); }

    bool AskBox(string title, double defHi, double defLo, bool defAlert, out double hi, out double lo, out bool alert)
    {
        hi = defHi; lo = defLo; alert = defAlert;
        string fmt = "F" + Digits;
        using (Form f = new Form())
        {
            f.Text = title; f.FormBorderStyle = FormBorderStyle.FixedDialog; f.StartPosition = FormStartPosition.CenterParent;
            f.MaximizeBox = false; f.MinimizeBox = false; f.ClientSize = new Size(340, 236);
            Label l1 = new Label(); l1.Text = "Box high value"; l1.SetBounds(16, 14, 220, 18);
            TextBox t1 = new TextBox(); t1.SetBounds(16, 34, 308, 24); t1.Text = defHi.ToString(fmt, Inv);
            Label l2 = new Label(); l2.Text = "Box low value"; l2.SetBounds(16, 68, 220, 18);
            TextBox t2 = new TextBox(); t2.SetBounds(16, 88, 308, 24); t2.Text = defLo.ToString(fmt, Inv);
            CheckBox cb = new CheckBox(); cb.Text = "Alerts"; cb.Checked = defAlert; cb.SetBounds(16, 124, 200, 22);
            Label note = new Label();
            note.Text = "Alert when price breaks out of the box (from inside to outside). The last closed candle must have closed inside the box - otherwise it is not counted as a break.";
            note.SetBounds(34, 148, 292, 48); note.ForeColor = Color.DimGray;
            Button ok = new Button(); ok.Text = "OK"; ok.SetBounds(168, 202, 75, 28);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(249, 202, 75, 28);
            double h = 0, lw = 0;
            ok.Click += delegate
            {
                if (!TryNum(t1.Text, out h) || !TryNum(t2.Text, out lw)) { MessageBox.Show(f, "Please enter valid numbers for the high and low values.", title); return; }
                if (h <= lw) { MessageBox.Show(f, "The high value must be greater than the low value.", title); return; }
                f.DialogResult = DialogResult.OK;
            };
            f.AcceptButton = ok; f.CancelButton = cancel;
            f.Controls.AddRange(new Control[] { l1, t1, l2, t2, cb, note, ok, cancel });
            if (f.ShowDialog(FindForm()) != DialogResult.OK) return false;
            hi = h; lo = lw; alert = cb.Checked;
            return true;
        }
    }

    double pendHi, pendLo; bool pendAlert;

    // Step 1: the window (high / low / alerts). Step 2: click the start candle on the chart.
    public void CreateBox()
    {
        SetTool("cursor");
        double last = 0;
        lock (Bars) { if (Bars.Count > 0) last = Bars[Bars.Count - 1].C; }
        if (last <= 0 || Sym.Length == 0) { MessageBox.Show(FindForm(), "Waiting for chart data from the EA.", "Create box"); return; }
        double hi, lo; bool al;
        if (!AskBox("Create box", last * 1.002, last * 0.998, true, out hi, out lo, out al)) return;
        pendHi = hi; pendLo = lo; pendAlert = al;
        SetTool("boxstart");                                   // waits for the click on the start candle
    }

    void PlaceBox(Point m)
    {
        long startT, lastT;
        lock (Bars)
        {
            int n = Bars.Count;
            if (n == 0) return;
            int bi = Math.Max(0, Math.Min(n - 1, (int)Math.Round(IdxAt(m.X))));
            startT = Bars[bi].T; lastT = Bars[n - 1].T;
        }
        Push();
        Drawing d = new Drawing();
        d.Kind = "rect"; d.IsAlertBox = true; d.BoxAlert = pendAlert; d.Sym = Sym;
        d.T1 = startT - TfSec / 2.0;                           // the box starts at the left side of the clicked candle
        d.T2 = lastT + 20L * TfSec; d.P1 = pendHi; d.P2 = pendLo; d.ExtR = true;
        Draw.Add(d);
        Sel = d;
        Tool = "cursor";
        if (ToolChanged != null) ToolChanged();
        Commit();
    }

    void EditBox(Drawing d)
    {
        double hi, lo; bool al;
        if (!AskBox("Edit box", Math.Max(d.P1, d.P2), Math.Min(d.P1, d.P2), d.BoxAlert, out hi, out lo, out al)) return;
        Push();
        d.P1 = hi; d.P2 = lo; d.BoxAlert = al; d.Armed = true; d.PrevIn = -1;
        Commit();
    }

    // Called on every tick. An alert box fires when price goes from INSIDE the box to OUTSIDE it, and only if the
    // last CLOSED candle closed inside the box. After firing it re-arms once a new candle has closed inside again.
    public void CheckBoxAlerts()
    {
        double lastT, closedT, closedC;
        lock (Bars)
        {
            int n = Bars.Count;
            if (n < 2) return;
            lastT = Bars[n - 1].T; closedT = Bars[n - 2].T; closedC = Bars[n - 2].C;
        }
        foreach (Drawing d in Draw)
        {
            if (!d.IsAlertBox || !d.BoxAlert || d.Sym != Sym) continue;
            double hi = Math.Max(d.P1, d.P2), lo = Math.Min(d.P1, d.P2);
            double t1 = Math.Min(d.T1, d.T2), t2 = Math.Max(d.T1, d.T2);
            bool inTime = (d.ExtL || lastT >= t1) && (d.ExtR || lastT <= t2 + TfSec);
            bool inside = Bid >= lo && Bid <= hi;
            bool closedInTime = (d.ExtL || closedT >= t1) && (d.ExtR || closedT <= t2);       // the candle belongs to the box
            bool closedInside = closedInTime && closedC >= lo && closedC <= hi;
            if (!inTime) { d.PrevIn = inside ? 1 : 0; continue; }
            if (!d.Armed && closedT >= d.FiredBarT && closedInside && inside) d.Armed = true;
            if (d.Armed && d.PrevIn == 1 && !inside && closedInside)
            {
                d.Armed = false; d.FiredBarT = lastT;
                d.Glow = true;
                d.Hidden = false;                       // a hidden box shows itself again
                Commit();
                if (Notify != null)
                    Notify(string.Format(Inv, "{0} broke {1} the box {2} - {3}", Sym, Bid > hi ? "ABOVE" : "BELOW", hi.ToString("F" + Digits, Inv), lo.ToString("F" + Digits, Inv)));
            }
            d.PrevIn = inside ? 1 : 0;
        }
        RefreshPossible();
    }

    // Could this alert box still produce a break at the live bar? (alerts on, the live bar is inside its time span,
    // the last closed candle closed inside it, and it is armed / will re-arm.)
    bool BoxCanBreak(Drawing d, double lastT, double closedT, double closedC)
    {
        if (!d.IsAlertBox || !d.BoxAlert) return false;
        double hi = Math.Max(d.P1, d.P2), lo = Math.Min(d.P1, d.P2), t1 = Math.Min(d.T1, d.T2), t2 = Math.Max(d.T1, d.T2);
        bool liveInTime = (d.ExtL || lastT >= t1) && (d.ExtR || lastT <= t2 + TfSec);
        bool closedInTime = (d.ExtL || closedT >= t1) && (d.ExtR || closedT <= t2);
        bool closedInside = closedInTime && closedC >= lo && closedC <= hi;
        bool armedOk = d.Armed || closedT >= d.FiredBarT;
        return liveInTime && closedInside && armedOk;
    }

    public bool RefreshPossible()
    {
        double lastT = 0, closedT = 0, closedC = 0; bool ok;
        lock (Bars)
        {
            ok = Bars.Count >= 2;
            if (ok) { lastT = Bars[Bars.Count - 1].T; closedT = Bars[Bars.Count - 2].T; closedC = Bars[Bars.Count - 2].C; }
        }
        if (!ok) return false;
        bool changed = false;
        foreach (Drawing d in Draw)
        {
            if (!d.IsAlertBox || d.Sym != Sym) continue;
            bool p = BoxCanBreak(d, lastT, closedT, closedC);
            if (p != d.PossibleNow) { d.PossibleNow = p; changed = true; }
        }
        if (changed) { Invalidate(); if (Changed != null) Changed(); }
        return changed;
    }

    public int PossibleCount()
    {
        int c = 0;
        foreach (Drawing d in Draw) if (d.IsAlertBox && d.BoxAlert && d.Sym == Sym && d.PossibleNow) c++;
        return c;
    }

    public void SetPossibleOnly(bool v)
    {
        PossibleOnly = v;
        Cfg.Set("possible", v ? "1" : "0");
        RefreshPossible();
        if (Sel != null && IsHidden(Sel)) Sel = null;
        if (Changed != null) Changed();
        Invalidate();
    }

    void Edges(Graphics g, Pen p, RectangleF r, bool left, bool right)
    {
        g.DrawLine(p, r.X, r.Y, r.Right, r.Y); g.DrawLine(p, r.X, r.Bottom, r.Right, r.Bottom);
        if (left) g.DrawLine(p, r.X, r.Y, r.X, r.Bottom);
        if (right) g.DrawLine(p, r.Right, r.Y, r.Right, r.Bottom);
    }

    void GlowFrame(Graphics g, RectangleF r, bool extL, bool extR)        // pulsing orange glow around the box frame
    {
        double s = 0.5 + 0.5 * Math.Sin(Environment.TickCount / 170.0);
        float[] w = { 18f, 12f, 7f };
        int[] a = { 30, 52, 86 };
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < w.Length; i++)
            using (Pen p = new Pen(Color.FromArgb((int)(a[i] * (0.55 + 0.9 * s)), 255, 171, 64), w[i]))
            {
                p.LineJoin = LineJoin.Round;
                Edges(g, p, r, !extL, !extR);
            }
        using (Pen p = new Pen(Color.FromArgb(255, 214, 120), 2.5f)) Edges(g, p, r, !extL, !extR);
        g.SmoothingMode = old;
    }

    // ---------- menus ----------
    protected override void OnMouseEnter(EventArgs e) { Focus(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { mouse = new Point(-1, -1); Invalidate(); base.OnMouseLeave(e); }

    void ShowChartMenu(Point at)
    {
        ContextMenuStrip m = new ContextMenuStrip();
        m.Items.Add("Background color...", null, delegate { PickCol(0); });
        ToolStripMenuItem cs = new ToolStripMenuItem("Candles");
        for (int i = 1; i < CNames.Length; i++)
        {
            int idx = i;
            cs.DropDownItems.Add(CNames[i] + " color...", null, delegate { PickCol(idx); });
        }
        m.Items.Add(cs);
        ToolStripMenuItem grid = new ToolStripMenuItem("Show grid lines");
        grid.Checked = ShowGrid;
        grid.Click += delegate { ShowGrid = !ShowGrid; Cfg.Set("grid", ShowGrid ? "1" : "0"); Invalidate(); };
        m.Items.Add(grid);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Reset appearance", null, delegate
        {
            for (int i = 0; i < Cols.Length; i++) { Cols[i] = CDef[i]; Cfg.Set(CKeys[i], CDef[i].ToArgb().ToString(Inv)); }
            ShowGrid = true; Cfg.Set("grid", "1");
            ApplyColors(); Invalidate();
        });
        m.Show(this, at);
    }

    void ShowMenu(Drawing d, Point at)
    {
        ContextMenuStrip m = new ContextMenuStrip();
        m.Items.Add("Rename...", null, delegate { Rename(d); });
        m.Items.Add(d.Kind == "rect" ? "Border color..." : (d.Kind == "vp" ? "Range line color..." : "Color..."), null, delegate
        {
            Color c;
            if (PickColor(d.Col, out c)) { Push(); d.Col = c; Commit(); }
        });
        if (d.IsAlertBox)
        {
            m.Items.Add("Edit high / low / alerts...", null, delegate { EditBox(d); });
            m.Items.Add(d.BoxAlert ? "Turn alerts off" : "Turn alerts on", null,
                delegate { Push(); d.BoxAlert = !d.BoxAlert; d.Armed = true; d.PrevIn = -1; Commit(); });
            if (d.Glow) m.Items.Add("Stop glow", null, delegate { d.Glow = false; Commit(); });
            m.Items.Add(new ToolStripSeparator());
        }
        if (d.Kind == "rect")
        {
            m.Items.Add("Fill color...", null, delegate
            {
                Color c;
                if (PickColor(d.FillCol, out c)) { Push(); d.FillCol = Color.FromArgb(d.FillCol.A, c); Commit(); }
            });
            ToolStripMenuItem op = new ToolStripMenuItem("Fill opacity");
            foreach (int pct in new int[] { 0, 10, 25, 40, 60, 80 })
            {
                int pc = pct;
                op.DropDownItems.Add(pc + "%", null, delegate { Push(); d.FillCol = Color.FromArgb(pc * 255 / 100, d.FillCol); Commit(); });
            }
            m.Items.Add(op);
            m.Items.Add("Text color...", null, delegate
            {
                Color c;
                if (PickColor(d.TextCol, out c)) { Push(); d.TextCol = c; Commit(); }
            });
            ToolStripMenuItem ext = new ToolStripMenuItem("Extend left");
            ext.Checked = d.ExtL;
            ext.Click += delegate { Push(); d.ExtL = !d.ExtL; Commit(); };
            m.Items.Add(ext);
            ToolStripMenuItem extR = new ToolStripMenuItem("Extend right");
            extR.Checked = d.ExtR;
            extR.Click += delegate { Push(); d.ExtR = !d.ExtR; Commit(); };
            m.Items.Add(extR);
        }
        if (d.Kind == "vp")
        {
            m.Items.Add("Up volume color...", null, delegate
            {
                Color c;
                if (PickColor(d.UpCol, out c)) { Push(); d.UpCol = Color.FromArgb(d.UpCol.A, c); Commit(); }
            });
            m.Items.Add("Down volume color...", null, delegate
            {
                Color c;
                if (PickColor(d.DnCol, out c)) { Push(); d.DnCol = Color.FromArgb(d.DnCol.A, c); Commit(); }
            });
            ToolStripMenuItem rows = new ToolStripMenuItem("Number of rows");
            foreach (int rc in new int[] { 12, 24, 48, 96 })
            {
                int r2 = rc;
                rows.DropDownItems.Add(rc.ToString(Inv), null, delegate { Push(); d.Rows = r2; Commit(); });
            }
            m.Items.Add(rows);
            ToolStripMenuItem wid = new ToolStripMenuItem("Histogram width");
            foreach (int wc in new int[] { 30, 50, 70, 90 })
            {
                int w2 = wc;
                wid.DropDownItems.Add(wc + "%", null, delegate { Push(); d.WidthPct = w2; Commit(); });
            }
            m.Items.Add(wid);
            m.Items.Add(d.Right ? "Place histogram on left" : "Place histogram on right", null, delegate { Push(); d.Right = !d.Right; Commit(); });
        }
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(d.Locked ? "Unlock" : "Lock", null, delegate { Push(); d.Locked = !d.Locked; Commit(); });
        m.Items.Add(d.Hidden ? "Show" : "Hide", null, delegate { Push(); d.Hidden = !d.Hidden; Commit(); });
        m.Items.Add("Delete", null, delegate { if (!d.Locked) Remove(d); });
        m.Show(this, at);
    }

    public static string Prompt(string title, string def)
    {
        Form f = new Form();
        f.Text = title; f.FormBorderStyle = FormBorderStyle.FixedDialog; f.StartPosition = FormStartPosition.CenterParent;
        f.ClientSize = new Size(300, 80); f.MaximizeBox = false; f.MinimizeBox = false;
        TextBox tb = new TextBox(); tb.SetBounds(10, 10, 280, 22); tb.Text = def;
        Button ok = new Button(); ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(215, 44, 75, 26);
        f.Controls.Add(tb); f.Controls.Add(ok); f.AcceptButton = ok;
        string r = f.ShowDialog() == DialogResult.OK ? tb.Text : null;
        f.Dispose();
        return r;
    }

    // ---------- mouse ----------
    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        downPt = e.Location; dragOff = Offset; pushed = false; dragMode = 0; dYLo = fLo; dYHi = fHi;
        if (e.Button == MouseButtons.Right)
        {
            Drawing h = HitAny(e.Location);
            if (h != null) { Choose(h); ShowMenu(h, e.Location); }
            else ShowChartMenu(e.Location);
            return;
        }
        if (e.Button != MouseButtons.Left || fSlot <= 0) return;

        if (e.X >= fPw)
        {
            if (e.Y >= Height - AxisH) { AutoY = true; Invalidate(); }
            else dragMode = 5;
            return;
        }

        if (Tool == "boxstart") { PlaceBox(e.Location); return; }
        if (Tool != "cursor")
        {
            double t, p;
            Snap(e.Location, out t, out p);
            if (!creating)
            {
                Push();
                cur = new Drawing();
                cur.Kind = Tool; cur.Sym = Sym; cur.T1 = cur.T2 = t; cur.P1 = cur.P2 = p;
                if (Tool == "text")
                {
                    string s = Prompt("Text", "");
                    if (string.IsNullOrEmpty(s)) { Pop(); cur = null; return; }
                    cur.Text = s;
                }
                Draw.Add(cur);
                if (cur.TwoPoint) creating = true; else Finish();
            }
            else { cur.T2 = t; cur.P2 = p; Finish(); }
            Invalidate();
            return;
        }

        if (Sel != null && !IsHidden(Sel) && Sel.Sym == Sym && Sel.TwoPoint && !Sel.Locked)
        {
            if (Dist(e.Location, PX(Sel.T1), PY(Sel.P1)) <= 8) { dragMode = 3; return; }
            if (Dist(e.Location, PX(Sel.T2), PY(Sel.P2)) <= 8) { dragMode = 4; return; }
        }
        Drawing hit = HitAny(e.Location);
        if (hit != null)
        {
            Choose(hit);
            if (hit.Locked) return;
            oI1 = T2I(hit.T1); oI2 = T2I(hit.T2); oP1 = hit.P1; oP2 = hit.P2;
            dragMode = 2;
        }
        else { if (Sel != null) Choose(null); dragMode = 1; }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        mouse = e.Location;
        double t, p;
        if (creating && cur != null) { Snap(e.Location, out t, out p); cur.T2 = t; cur.P2 = p; }
        else if (dragMode == 1)
        {
            Offset = Clamp(dragOff + (int)Math.Round((e.X - downPt.X) / fSlot), 0, Math.Max(0, Bars.Count - 20));
            int dy = e.Y - downPt.Y;
            if (AutoY && Math.Abs(dy) > 4) AutoY = false;
            if (!AutoY) { double dp = dy / (double)fPh * (dYHi - dYLo); YLo = dYLo + dp; YHi = dYHi + dp; }
        }
        else if (dragMode == 2 && Sel != null)
        {
            if (!pushed && Dist(e.Location, downPt.X, downPt.Y) > 2) { Push(); pushed = true; }
            double dI = (e.X - downPt.X) / fSlot, dP = -(e.Y - downPt.Y) / (double)fPh * (dYHi - dYLo);
            Sel.T1 = I2T(oI1 + dI); Sel.P1 = oP1 + dP; Sel.T2 = I2T(oI2 + dI); Sel.P2 = oP2 + dP;
        }
        else if ((dragMode == 3 || dragMode == 4) && Sel != null)
        {
            if (!pushed) { Push(); pushed = true; }
            Snap(e.Location, out t, out p);
            if (dragMode == 3) { Sel.T1 = t; Sel.P1 = p; } else { Sel.T2 = t; Sel.P2 = p; }
        }
        else if (dragMode == 5)
        {
            if (AutoY) { AutoY = false; YLo = dYLo; YHi = dYHi; }
            double c = (dYLo + dYHi) / 2, r = (dYHi - dYLo) * Math.Exp((e.Y - downPt.Y) * 0.004) / 2;
            YLo = c - r; YHi = c + r;
        }

        if (dragMode == 0 && !creating)
            Cursor = e.X >= fPw ? Cursors.SizeNS : (Tool == "cursor" && HitAny(e.Location) != null ? Cursors.Hand : Cursors.Cross);
        Invalidate();
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (creating && cur != null && Dist(e.Location, downPt.X, downPt.Y) > 6)
        {
            double t, p;
            Snap(e.Location, out t, out p);
            cur.T2 = t; cur.P2 = p;
            Finish();
        }
        else if (dragMode >= 2 && dragMode <= 4 && pushed) { Commit(); if (Sel != null) RequestProfile(Sel); }
        dragMode = 0;
        base.OnMouseUp(e);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (e.X >= fPw) { AutoY = true; Invalidate(); }
        else if (Tool == "cursor" && Sel == null) { Offset = 0; Invalidate(); }
        base.OnMouseDoubleClick(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        VisBars = Clamp((int)(VisBars * (e.Delta > 0 ? 0.85 : 1.18)), 20, 1500);
        Invalidate();
        base.OnMouseWheel(e);
    }
}

class SideBar : Control
{
    public string Tool = "cursor";
    public bool Magnet, LockAll, HideAll;
    public event Action<string> Pick;
    static readonly string[] Keys = { "cursor", "trend", "ray", "hline", "vline", "rect", "fib", "vp", "cbox", "text", "-", "magnet", "lock", "hide", "trash" };
    static readonly string[] Tips = { "Cursor (Esc)", "Trend Line (Alt+T)", "Ray", "Horizontal Line (Alt+H)", "Vertical Line (Alt+V)",
        "Rectangle (Alt+R)", "Fib Retracement (Alt+F)", "Fixed Range Volume Profile (Alt+P)", "Create Box (alert box)", "Text", "", "Magnet Mode", "Lock All Drawings", "Hide All Drawings", "Remove Drawings" };
    readonly ToolTip tip = new ToolTip();
    int hover = -1;
    const int IW = 46, IH = 40;

    public SideBar()
    {
        Width = IW; DoubleBuffered = true;
        SetStyle(ControlStyles.Selectable, false);
    }

    Rectangle R(int i)
    {
        int y = 6;
        for (int k = 0; k < i; k++) y += Keys[k] == "-" ? 12 : IH;
        return new Rectangle(0, y, IW, Keys[i] == "-" ? 12 : IH);
    }

    bool Active(string k)
    {
        return k == Tool || (k == "cbox" && Tool == "boxstart") || (k == "magnet" && Magnet) || (k == "lock" && LockAll) || (k == "hide" && HideAll);
    }

    public static void Icon(Graphics g, string k, float cx, float cy, float s, Color c, bool alt)
    {
        GraphicsState st = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(cx, cy);
        g.ScaleTransform(s, s);
        using (Pen p = new Pen(c, 1.6f))
        using (SolidBrush b = new SolidBrush(c))
        {
            switch (k)
            {
                case "cursor":
                    g.DrawPolygon(p, new PointF[] { new PointF(-5, -8), new PointF(-5, 6), new PointF(-1.5f, 2.5f), new PointF(1, 8.5f), new PointF(3.5f, 7.5f), new PointF(1, 1.5f), new PointF(6, 1.5f) });
                    break;
                case "trend":
                    g.DrawLine(p, -8, 7, 8, -7); g.DrawEllipse(p, -11, 4, 5, 5); g.DrawEllipse(p, 6, -9, 5, 5);
                    break;
                case "ray":
                    g.DrawLine(p, -8, 7, 9, -8); g.DrawEllipse(p, -11, 4, 5, 5);
                    g.DrawLine(p, 9, -8, 3, -7); g.DrawLine(p, 9, -8, 8, -2);
                    break;
                case "hline": g.DrawLine(p, -10, 0, 10, 0); g.DrawEllipse(p, -2.5f, -2.5f, 5, 5); break;
                case "vline": g.DrawLine(p, 0, -10, 0, 10); g.DrawEllipse(p, -2.5f, -2.5f, 5, 5); break;
                case "rect": g.DrawRectangle(p, -8, -6, 16, 12); break;
                case "fib":
                    foreach (float y in new float[] { -8, -3, 2, 7 }) g.DrawLine(p, -9, y, 9, y);
                    break;
                case "text": using (Font f = new Font("Segoe UI", 12f, FontStyle.Bold)) g.DrawString("T", f, b, -7, -11); break;
                case "magnet":
                    g.DrawArc(p, -7, -8, 14, 14, 180, 180); g.DrawLine(p, -7, -1, -7, 7); g.DrawLine(p, 7, -1, 7, 7);
                    break;
                case "lock":
                    if (alt) g.FillRectangle(b, -6, -1, 12, 9); else g.DrawRectangle(p, -6, -1, 12, 9);
                    g.DrawArc(p, -4, -9, 8, 10, 180, 180);
                    break;
                case "hide":
                    g.DrawEllipse(p, -9, -5, 18, 10); g.FillEllipse(b, -2.5f, -2.5f, 5, 5);
                    if (alt) g.DrawLine(p, -8, 8, 8, -8);
                    break;
                case "vp":
                    {
                        float[] ys = { -8, -4, 0, 4, 8 }, ws = { 7, 13, 18, 11, 5 };
                        for (int i = 0; i < ys.Length; i++) g.FillRectangle(b, -9, ys[i] - 1.3f, ws[i], 2.6f);
                        break;
                    }
                case "cbox":
                    g.DrawRectangle(p, -9, -7, 18, 14); g.DrawLine(p, -3, 0, 3, 0); g.DrawLine(p, 0, -3, 0, 3);
                    break;
                case "tree":
                    g.DrawRectangle(p, -9, -9, 5, 5); g.DrawLine(p, 0, -6.5f, 9, -6.5f);
                    g.DrawLine(p, -6.5f, -4, -6.5f, 7); g.DrawLine(p, -6.5f, 1, 9, 1); g.DrawLine(p, -6.5f, 7, 9, 7);
                    break;
                case "trash":
                    g.DrawLine(p, -8, -5, 8, -5); g.DrawRectangle(p, -6, -5, 12, 13); g.DrawLine(p, -2, -8, 2, -8);
                    break;
            }
        }
        g.Restore(st);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Color.FromArgb(30, 34, 45));
        using (Pen sep = new Pen(Color.FromArgb(60, 255, 255, 255)))
            g.DrawLine(sep, IW - 1, 0, IW - 1, Height);
        for (int i = 0; i < Keys.Length; i++)
        {
            Rectangle r = R(i);
            if (Keys[i] == "-")
            {
                using (Pen sep = new Pen(Color.FromArgb(60, 255, 255, 255))) g.DrawLine(sep, 8, r.Y + 6, IW - 9, r.Y + 6);
                continue;
            }
            bool on = Active(Keys[i]);
            if (on || i == hover)
                using (SolidBrush hb = new SolidBrush(on ? Color.FromArgb(70, 41, 98, 255) : Color.FromArgb(40, 255, 255, 255)))
                    g.FillRectangle(hb, r.X + 3, r.Y + 2, r.Width - 8, r.Height - 4);
            Icon(g, Keys[i], r.X + IW / 2 - 1, r.Y + IH / 2, 1f, on ? Color.White : Color.FromArgb(170, 175, 190), Keys[i] == "hide" && HideAll || Keys[i] == "lock" && LockAll);
        }
    }

    int At(Point m)
    {
        for (int i = 0; i < Keys.Length; i++) if (Keys[i] != "-" && R(i).Contains(m)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int i = At(e.Location);
        if (i != hover)
        {
            hover = i;
            if (i >= 0) tip.Show(Tips[i], this, IW + 4, R(i).Y + 12); else tip.Hide(this);
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { hover = -1; tip.Hide(this); Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        int i = At(e.Location);
        if (i < 0 || e.Button != MouseButtons.Left) return;
        string k = Keys[i];
        if (k == "magnet") Magnet = !Magnet;
        else if (k == "lock") LockAll = !LockAll;
        else if (k == "hide") HideAll = !HideAll;
        else if (k != "trash" && k != "cbox") Tool = k;
        Invalidate();
        if (Pick != null) Pick(k);
    }
}

class ObjectTree : Control
{
    public ChartView Chart;
    public event Action CloseClicked;
    int hoverRow = -1, hoverBtn = -1, scroll = 0;
    bool hoverClose;
    const int HeadH = 72, RowH = 30;
    bool hoverOpt;

    public ObjectTree() { DoubleBuffered = true; SetStyle(ControlStyles.Selectable, false); }

    List<Drawing> Items()
    {
        List<Drawing> l = new List<Drawing>();
        foreach (Drawing d in Chart.Draw) if (d.Sym == Chart.Sym) l.Add(d);
        l.Reverse();
        return l;
    }

    int BtnAt(int x)
    {
        int rel = Width - x;
        return rel > 0 && rel <= 90 ? 2 - (rel - 1) / 30 : -1;   // 0 eye, 1 lock, 2 trash
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Color.FromArgb(30, 34, 45));
        Color dim = Color.FromArgb(150, 155, 170), bright = Color.FromArgb(220, 224, 235);
        using (Font bold = new Font("Segoe UI", 9.5f, FontStyle.Bold))
        using (Font f = new Font("Segoe UI", 9f))
        using (SolidBrush tb = new SolidBrush(bright))
        using (SolidBrush db = new SolidBrush(dim))
        using (Pen sep = new Pen(Color.FromArgb(60, 255, 255, 255)))
        using (Pen acc = new Pen(Color.FromArgb(41, 98, 255), 2f))
        {
            g.DrawLine(sep, 0, 0, 0, Height);
            g.DrawString("Object Tree", bold, tb, 14, 11);
            g.DrawLine(sep, 0, 39, Width, 39);
            g.DrawLine(acc, 12, 38, 98, 38);
            // option strip: "Possible breaks" - auto-hides alert boxes that cannot break at the live bar
            if (hoverOpt) using (SolidBrush ob = new SolidBrush(Color.FromArgb(25, 255, 255, 255))) g.FillRectangle(ob, 1, 40, Width - 1, HeadH - 41);
            bool on2 = Chart.PossibleOnly;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen cp = new Pen(on2 ? Color.FromArgb(41, 98, 255) : dim, 1.6f))
            {
                if (on2)
                {
                    using (SolidBrush ab = new SolidBrush(Color.FromArgb(41, 98, 255))) g.FillRectangle(ab, 14, 49, 15, 15);
                    using (Pen tp = new Pen(Color.White, 2f)) { g.DrawLine(tp, 17, 56, 20, 60); g.DrawLine(tp, 20, 60, 26, 52); }
                }
                else g.DrawRectangle(cp, 14, 49, 15, 15);
            }
            g.SmoothingMode = SmoothingMode.Default;
            g.DrawString("Possible breaks" + (on2 ? "  (" + Chart.PossibleCount() + ")" : ""), f, tb, 38, 48);
            g.DrawLine(sep, 0, HeadH - 1, Width, HeadH - 1);
            using (Pen xp = new Pen(hoverClose ? Color.White : dim, 1.6f))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawLine(xp, Width - 26, 14, Width - 16, 24); g.DrawLine(xp, Width - 16, 14, Width - 26, 24);
                g.SmoothingMode = SmoothingMode.Default;
            }

            List<Drawing> items = Items();
            if (items.Count == 0)
            {
                g.DrawString("No drawings yet.\nPick a tool on the left\nand draw on the chart.", f, db, 16, HeadH + 16);
                return;
            }
            for (int r = scroll; r < items.Count; r++)
            {
                int y = HeadH + (r - scroll) * RowH;
                if (y > Height) break;
                Drawing d = items[r];
                bool sel = d == Chart.Sel;
                if (sel) using (SolidBrush sb = new SolidBrush(Color.FromArgb(60, 41, 98, 255))) g.FillRectangle(sb, 1, y, Width - 1, RowH);
                else if (r == hoverRow) using (SolidBrush hb = new SolidBrush(Color.FromArgb(25, 255, 255, 255))) g.FillRectangle(hb, 1, y, Width - 1, RowH);
                bool hid = Chart.IsHidden(d);
                Color ic = hid ? Color.FromArgb(100, 105, 120) : d.Col;
                SideBar.Icon(g, d.Kind, 22, y + RowH / 2, 0.7f, ic, false);
                g.DrawString(d.Name, f, hid ? db : tb, 42, y + 6);
                for (int b = 0; b < 3; b++)
                {
                    float bx = Width - 90 + b * 30 + 15, by = y + RowH / 2;
                    bool hv = r == hoverRow && b == hoverBtn;
                    bool on = (b == 0 && d.Hidden) || (b == 1 && d.Locked);
                    string key = b == 0 ? "hide" : (b == 1 ? "lock" : "trash");
                    SideBar.Icon(g, key, bx, by, 0.65f, hv || on ? Color.White : dim, on);
                }
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool hc = e.Y < 40 && e.X > Width - 38;
        if (hc != hoverClose) { hoverClose = hc; Invalidate(); }
        bool ho = e.Y >= 40 && e.Y < HeadH;
        if (ho != hoverOpt) { hoverOpt = ho; Invalidate(); }
        int r = e.Y >= HeadH ? (e.Y - HeadH) / RowH + scroll : -1;
        if (r >= Items().Count) r = -1;
        int b = r >= 0 ? BtnAt(e.X) : -1;
        if (r != hoverRow || b != hoverBtn) { hoverRow = r; hoverBtn = b; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { hoverRow = -1; hoverBtn = -1; hoverClose = false; hoverOpt = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        List<Drawing> items = Items();
        if (hoverRow >= 0 && hoverRow < items.Count && hoverBtn < 0) Chart.Rename(items[hoverRow]);
        base.OnMouseDoubleClick(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && e.Y < 40 && e.X > Width - 38) { if (CloseClicked != null) CloseClicked(); return; }
        if (e.Button == MouseButtons.Left && e.Y >= 40 && e.Y < HeadH) { Chart.SetPossibleOnly(!Chart.PossibleOnly); Invalidate(); return; }
        List<Drawing> items = Items();
        if (hoverRow < 0 || hoverRow >= items.Count || e.Button != MouseButtons.Left) return;
        Drawing d = items[hoverRow];
        if (hoverBtn == 0) { Chart.Push(); d.Hidden = !d.Hidden; Chart.Commit(); }
        else if (hoverBtn == 1) { Chart.Push(); d.Locked = !d.Locked; Chart.Commit(); }
        else if (hoverBtn == 2) { if (!d.Locked) Chart.Remove(d); }
        else Chart.Choose(d);
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int max = Math.Max(0, Items().Count - (Height - HeadH) / RowH);
        scroll = Math.Max(0, Math.Min(max, scroll + (e.Delta > 0 ? -1 : 1)));
        Invalidate();
        base.OnMouseWheel(e);
    }
}

class RightBar : Control
{
    public bool Active;
    public event Action Toggle;
    bool hover;
    readonly ToolTip tip = new ToolTip();

    public RightBar()
    {
        Width = 46; DoubleBuffered = true;
        SetStyle(ControlStyles.Selectable, false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Color.FromArgb(30, 34, 45));
        using (Pen sep = new Pen(Color.FromArgb(60, 255, 255, 255))) g.DrawLine(sep, 0, 0, 0, Height);
        if (Active || hover)
            using (SolidBrush hb = new SolidBrush(Active ? Color.FromArgb(70, 41, 98, 255) : Color.FromArgb(40, 255, 255, 255)))
                g.FillRectangle(hb, 5, 6, Width - 9, 40);
        SideBar.Icon(g, "tree", Width / 2 + 1, 26, 1f, Active ? Color.White : Color.FromArgb(170, 175, 190), false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        bool h = e.Y >= 6 && e.Y <= 46;
        if (h != hover)
        {
            hover = h;
            if (h) tip.Show(Active ? "Close Object Tree" : "Open Object Tree", this, -130, 16); else tip.Hide(this);
            Invalidate();
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { hover = false; tip.Hide(this); Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && e.Y >= 6 && e.Y <= 46) { tip.Hide(this); if (Toggle != null) Toggle(); }
    }
}

class MainForm : Form
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly string[] TfNames = { "M1", "M5", "M15", "M30", "H1", "H4", "D1", "W1", "MN1" };
    static readonly int[] TfSecs = { 60, 300, 900, 1800, 3600, 14400, 86400, 604800, 2592000 };
    const int Port = 9090;

    readonly ChartView chart = new ChartView();
    readonly SideBar side = new SideBar();
    readonly RightBar rbar = new RightBar();
    readonly ObjectTree tree = new ObjectTree();
    readonly ComboBox symBox = new ComboBox(), tfBox = new ComboBox(), tzBox = new ComboBox();
    readonly Label status = new Label();
    readonly object sendLock = new object();
    readonly Dictionary<int, List<Bar>> prof = new Dictionary<int, List<Bar>>();
    readonly Dictionary<int, int> profTf = new Dictionary<int, int>();
    TcpClient client;
    bool suppress;
    int liveTick;

    static Label Lbl(string t)
    {
        Label l = new Label();
        l.Text = t; l.AutoSize = true; l.ForeColor = Color.FromArgb(209, 212, 220); l.Padding = new Padding(8, 5, 0, 0);
        return l;
    }

    void InitTz()
    {
        List<TzItem> l = new List<TzItem>();
        TzItem t;
        t = new TzItem(); t.Key = "local"; t.Text = "PC local time"; t.Tz = TimeZoneInfo.Local; l.Add(t);
        t = new TzItem(); t.Key = "utc"; t.Text = "UTC"; t.Tz = TimeZoneInfo.Utc; l.Add(t);
        t = new TzItem(); t.Key = "broker"; t.Text = "Broker (server) time"; t.Tz = null; l.Add(t);
        try
        {
            foreach (TimeZoneInfo z in TimeZoneInfo.GetSystemTimeZones())
            {
                t = new TzItem(); t.Key = z.Id; t.Text = z.DisplayName; t.Tz = z; l.Add(t);
            }
        }
        catch { }
        tzBox.Items.AddRange(l.ToArray());
        string saved = Cfg.Get("tz", "local");
        int sel = 0;
        for (int i = 0; i < l.Count; i++) if (l[i].Key == saved) sel = i;
        tzBox.SelectedIndex = sel;
        chart.Tz = l[sel].Tz;
        tzBox.SelectedIndexChanged += delegate
        {
            TzItem it = tzBox.SelectedItem as TzItem;
            if (it == null) return;
            chart.Tz = it.Tz;
            Cfg.Set("tz", it.Key);
            chart.Invalidate();
            chart.Focus();
        };
    }

    void SetTree(bool open)
    {
        tree.Visible = open;
        rbar.Active = open;
        rbar.Invalidate();
        Cfg.Set("tree", open ? "1" : "0");
    }

    public MainForm()
    {
        Text = "MT5 Chart"; Width = 1450; Height = 820; BackColor = Color.FromArgb(19, 23, 34);
        KeyPreview = true;

        FlowLayoutPanel top = new FlowLayoutPanel();
        top.Dock = DockStyle.Top; top.Height = 34; top.Padding = new Padding(4, 4, 0, 0); top.BackColor = Color.FromArgb(30, 34, 45);
        symBox.DropDownStyle = ComboBoxStyle.DropDownList; symBox.Width = 120;
        tfBox.DropDownStyle = ComboBoxStyle.DropDownList; tfBox.Width = 70;
        tfBox.Items.AddRange(TfNames); tfBox.SelectedIndex = 0;
        tzBox.DropDownStyle = ComboBoxStyle.DropDownList; tzBox.Width = 230; tzBox.DropDownWidth = 380;
        Button latest = new Button();
        latest.Text = "Latest"; latest.Height = 24;
        latest.Click += delegate { chart.Offset = 0; chart.Invalidate(); chart.Focus(); };
        status.AutoSize = true; status.Padding = new Padding(12, 5, 0, 0);
        top.Controls.AddRange(new Control[] { Lbl("Symbol"), symBox, Lbl("TF"), tfBox, Lbl("Time zone"), tzBox, latest, status });

        chart.Dock = DockStyle.Fill;
        tree.Chart = chart; tree.Dock = DockStyle.Right; tree.Width = 250;
        rbar.Dock = DockStyle.Right;
        side.Dock = DockStyle.Left;
        Controls.Add(chart);
        Controls.Add(tree);
        Controls.Add(rbar);
        Controls.Add(side);
        Controls.Add(top);
        InitTz();
        SetTree(Cfg.Get("tree", "1") == "1");

        rbar.Toggle += delegate { SetTree(!tree.Visible); };
        tree.CloseClicked += delegate { SetTree(false); };
        side.Pick += delegate(string k)
        {
            switch (k)
            {
                case "magnet": chart.Magnet = side.Magnet; break;
                case "lock": chart.SetAllLocked(side.LockAll); break;
                case "hide": chart.SetAllHidden(side.HideAll); break;
                case "cbox": chart.CreateBox(); break;
                case "trash":
                    if (MessageBox.Show(this, "Remove all drawings for this symbol?", "Remove drawings", MessageBoxButtons.YesNo) == DialogResult.Yes) chart.RemoveAll();
                    break;
                default: chart.SetTool(k); break;
            }
            chart.Focus();
        };
        chart.ToolChanged += delegate { side.Tool = chart.Tool; side.Invalidate(); };
        chart.Changed += delegate { tree.Invalidate(); };
        chart.Notify += delegate(string msg)
        {
            PlayAlert();
            status.ForeColor = Color.Orange; status.Text = "ALERT: " + msg;
            alertTimer.Stop(); alertTimer.Start();
            bool anyHidden = false;
            foreach (Drawing d in chart.Draw) if (d.Hidden && d.Sym == chart.Sym) anyHidden = true;
            if (!anyHidden) { side.HideAll = false; side.Invalidate(); }       // the toolbar eye shows "visible" again
        };
        alertTimer.Interval = 12000;
        alertTimer.Tick += delegate { alertTimer.Stop(); status.ForeColor = stOk ? Color.LimeGreen : Color.Orange; status.Text = stText; };
        KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (symBox.Focused || tfBox.Focused || tzBox.Focused) return;
            if (chart.OnKey(e.KeyCode, e.Control, e.Alt)) { e.Handled = true; e.SuppressKeyPress = true; }
        };

        symBox.SelectedIndexChanged += OnPick;
        tfBox.SelectedIndexChanged += OnPick;

        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
        t.Interval = 100;
        t.Tick += delegate
        {
            if (chart.Dirty) { chart.Dirty = false; chart.Invalidate(); }
            if (++liveTick % 100 == 0) chart.RefreshLive();     // every ~10 s
        };
        chart.SendCmd += Send;
        t.Start();

        SetStatus(false, "Waiting for EA on 127.0.0.1:" + Port + " ...");
        Thread th = new Thread(Listen);
        th.IsBackground = true;
        th.Start();
    }

    void UI(Action a) { if (IsHandleCreated) BeginInvoke(a); }

    bool stOk; string stText = "";
    readonly System.Windows.Forms.Timer alertTimer = new System.Windows.Forms.Timer();

    void SetStatus(bool ok, string text)
    {
        UI(delegate { stOk = ok; stText = text; status.ForeColor = ok ? Color.LimeGreen : Color.Orange; status.Text = text; });
    }

    void PlayAlert()                       // three alert sounds in a row
    {
        int n = 1;
        try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
        t.Interval = 450;
        t.Tick += delegate
        {
            if (n >= 3) { t.Stop(); t.Dispose(); return; }
            n++;
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        };
        t.Start();
    }

    void OnPick(object s, EventArgs e)
    {
        if (suppress || symBox.SelectedItem == null || tfBox.SelectedItem == null) return;
        lock (chart.Bars) chart.Bars.Clear();
        chart.Offset = 0; chart.AutoY = true;
        chart.Invalidate();
        Send("SUB|" + symBox.SelectedItem + "|" + tfBox.SelectedItem);
    }

    void Send(string s)
    {
        lock (sendLock)
        {
            if (client == null) return;
            try { byte[] b = Encoding.ASCII.GetBytes(s + "\n"); client.GetStream().Write(b, 0, b.Length); }
            catch { }
        }
    }

    void Listen()
    {
        TcpListener l;
        try { l = new TcpListener(IPAddress.Loopback, Port); l.Start(); }
        catch (Exception ex) { SetStatus(false, "Cannot open port " + Port + ": " + ex.Message); return; }
        while (true)
        {
            TcpClient c = l.AcceptTcpClient();
            lock (sendLock) { client = c; }
            chart.OffsetKnown = false;
            SetStatus(true, "Connected to EA");
            try
            {
                StreamReader r = new StreamReader(c.GetStream(), Encoding.ASCII);
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    try { HandleLine(line); } catch { }
                }
            }
            catch { }
            lock (sendLock) { client = null; }
            try { c.Close(); } catch { }
            SetStatus(false, "EA disconnected - waiting ...");
        }
    }

    static Bar ParseBar(string[] p, int o)
    {
        Bar b = new Bar();
        b.T = long.Parse(p[o], Inv);
        b.O = double.Parse(p[o + 1], Inv); b.H = double.Parse(p[o + 2], Inv);
        b.L = double.Parse(p[o + 3], Inv); b.C = double.Parse(p[o + 4], Inv);
        b.V = double.Parse(p[o + 5], Inv);
        return b;
    }

    void HandleLine(string line)
    {
        string[] p = line.Split('|');
        switch (p[0])
        {
            case "L":
                string[] names = p[1].Split(',');
                UI(delegate { suppress = true; symBox.Items.Clear(); symBox.Items.AddRange(names); suppress = false; });
                break;
            case "S":
                lock (chart.Bars) chart.Bars.Clear();
                chart.Digits = int.Parse(p[2], Inv);
                int ti = Array.IndexOf(TfNames, p[3]);
                if (ti >= 0) chart.TfSec = TfSecs[ti];
                chart.Offset = 0; chart.AutoY = true;
                string sym = p[1], tf = p[3];
                UI(delegate
                {
                    suppress = true; symBox.SelectedItem = sym; tfBox.SelectedItem = tf; suppress = false;
                    chart.SetTool("cursor");
                    chart.Sym = sym; chart.Sel = null;
                    side.LockAll = false; side.HideAll = false; side.Invalidate();
                    tree.Invalidate(); chart.Invalidate();
                });
                break;
            case "Z":
                int off = int.Parse(p[1], Inv);
                if (!chart.OffsetKnown || chart.BrokerOffset != off)
                {
                    chart.BrokerOffset = off; chart.OffsetKnown = true;
                    SetStatus(true, string.Format(Inv, "Connected to EA (broker time = UTC{0}{1:0.##}h)", off >= 0 ? "+" : "-", Math.Abs(off) / 3600.0));
                }
                break;
            case "K":
                chart.TickSize = double.Parse(p[1], Inv);
                break;
            case "E":
                UI(delegate { chart.RequestAllProfiles(); });
                break;
            case "PS":
                prof[int.Parse(p[1], Inv)] = new List<Bar>();
                profTf[int.Parse(p[1], Inv)] = int.Parse(p[2], Inv);
                break;
            case "P":
                List<Bar> pl;
                if (prof.TryGetValue(int.Parse(p[1], Inv), out pl)) pl.Add(ParseBar(p, 2));
                break;
            case "PE":
                {
                    int pid = int.Parse(p[1], Inv);
                    List<Bar> done;
                    if (prof.TryGetValue(pid, out done))
                    {
                        Bar[] arr = done.ToArray();
                        int ptf = profTf[pid];
                        prof.Remove(pid);
                        UI(delegate
                        {
                            foreach (Drawing d in chart.Draw)
                                if (d.Id == pid) { d.ProfBars = arr; d.ProfTf = ptf; d.ProfSym = d.Sym; d.ProfS = d.ReqS; d.ProfE = d.ReqE; }
                            chart.Invalidate();
                        });
                    }
                    break;
                }
            case "H":
                lock (chart.Bars) chart.Bars.Add(ParseBar(p, 1));
                break;
            case "B":
                Bar nb = ParseBar(p, 1);
                lock (chart.Bars)
                {
                    List<Bar> bars = chart.Bars;
                    int k = bars.Count - 1;
                    while (k >= 0 && bars[k].T > nb.T) k--;
                    if (k >= 0 && bars[k].T == nb.T) bars[k] = nb; else bars.Insert(k + 1, nb);
                    if (bars.Count > 5000) bars.RemoveAt(0);
                }
                break;
            case "T":
                chart.Bid = double.Parse(p[1], Inv);
                chart.Ask = double.Parse(p[2], Inv);
                UI(delegate { chart.CheckBoxAlerts(); });
                break;
        }
        chart.Dirty = true;
    }
}

static class Program
{
    static void Report(object ex)
    {
        string msg = "MT5 Chart error:\r\n\r\n" + ex;
        try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "MT5Chart_error.txt"), msg); } catch { }
        try { MessageBox.Show(msg, "MT5 Chart", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
    }

    [STAThread]
    static void Main()
    {
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Report(e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Report(e.ExceptionObject); };
            Application.EnableVisualStyles();
            Application.Run(new MainForm());
        }
        catch (Exception ex) { Report(ex); }
    }
}
