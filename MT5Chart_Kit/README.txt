MT5 CHART KIT
=============
A standalone Windows chart app for MetaTrader 5. No Python, no third-party libraries.

FILES
  MT5Chart.exe        The app (double-click to run).
  MT5Chart.cs         Full source code of the app.
  build.bat           Rebuilds MT5Chart.exe from MT5Chart.cs using the C# compiler
                      that ships with Windows (no installs needed).
  MT5\ChartFeed.mq5   The MT5 Expert Advisor that streams candles to the app.

SETUP (one time)
  1. In MT5: Tools > Options > Expert Advisors > tick "Allow WebRequest for listed URL"
     and add:  127.0.0.1
  2. In MT5: File > Open Data Folder, then copy MT5\ChartFeed.mq5 into MQL5\Experts.
  3. Open it in MetaEditor and press F7 to compile.
  4. Double-click MT5Chart.exe. The status should say "Waiting for EA...".
  5. In MT5, drag the ChartFeed EA onto any chart. The app status turns green:
     "Connected to EA".

Keep MT5 running with the EA attached - it is the data source.
If the app stays on "Waiting", check the Experts tab in MT5 for a socket error.

USING THE APP
  Symbol / TF dropdowns   Switch symbol and timeframe from the app.
  Time zone dropdown      PC local time, UTC, Broker time, or any Windows time zone
                          (e.g. Sri Jayawardenepura, UTC+05:30). Needs ChartFeed EA v1.10+.
  Mouse wheel             Zoom.
  Drag chart              Pan (both directions).
  Drag price axis         Rescale price. "Auto" button or double-click axis = reset.
  Double-click chart      Jump to latest candle (also the "Latest" button).

  RIGHT-CLICK EMPTY CHART Background color, Candles > body / border / wick colors
                          (up and down separately), grid on/off, Reset appearance.
                          Settings are remembered.

  Left toolbar            Cursor, Trend Line, Ray, Horizontal Line, Vertical Line,
                          Rectangle (box), Fib Retracement, Fixed Range Volume Profile, Text | Magnet, Lock all,
                          Hide all, Remove all.
  Draw                    Click-click or click-drag. Tool returns to Cursor when done.
  Edit                    Click to select, drag to move, drag handles to resize.
  Right-click drawing     Rename / Color / Lock / Hide / Delete.
  Box (Rectangle)         Right-click: Rename (the name is drawn inside the box,
                          top-left corner), Border color, Fill color, Fill opacity,
                          Text color, Extend left / Extend right (tick to run the box off
                          that edge of the chart; use both for a full-width band).

  Volume Profile          Pick the tool, then click two points (or drag) to set the time range.
                          Draws up/down volume per price row, red POC line and the 70% Value
                          Area (VAH/VAL). Right-click: up/down volume colors, number of rows,
                          histogram width, left/right placement.
                          Calculated like TradingView: lower-timeframe candles from the EA
                          (M1, then M5, M15, M30, H1, H4, D1 - the first with under 5000 bars
                          in the range), rows made of whole ticks, up volume = close >= open,
                          value area built two rows at a time from the POC. A small label
                          above the profile shows which timeframe the data came from.
                          Needs ChartFeed EA v1.20 (recompile + re-attach). Profiles that reach
                          the newest candle refresh every ~10 seconds.

  Object Tree             Icon strip on the far right opens/closes it (like TradingView);
                          the X in its header closes it too. Click a row to select,
                          double-click to rename, eye = hide, padlock = lock, bin = delete.

CREATE BOX (alert box)
  1. Click the "Create Box" tool (box with a plus, after the Volume Profile tool). A window opens:
       Box high value / Box low value   the price range of the box
       Alerts                           tick it to get an alert when price breaks out of the box
  2. Press OK, then CLICK THE START CANDLE on the chart. The candle under the mouse is highlighted;
     the box starts at the left side of that candle and runs to the right. (Esc cancels.)
  Move / resize it like any box; right-click it > "Edit high / low / alerts..." to change the values.
  Alert rule: it fires when price goes from INSIDE the box to OUTSIDE (above the high or below
  the low) AND the last closed candle closed inside the box (the candle must be at or after the
  start candle). If the last closed candle closed outside, the move is not counted as a break.
  After it fires it re-arms when a new candle has closed inside the box again.
  When an alert fires: the box frame glows (pulsing orange) until you click the box, three alert
  sounds play, a message shows in the status line at the top, and if the box was hidden it is
  shown again automatically.

POSSIBLE BREAKS (Object Tree)
  The Object Tree has a tick box called "Possible breaks". While it is ticked, the app looks at the
  live bar and keeps only the alert boxes (alerts ON) that could still break right now:
    - shown   : the live bar is inside the box's time span, the last closed candle closed inside the
                box, and the box can still fire in this bar.
    - hidden  : boxes that could not break (last closed candle outside, box already fired in this
                live bar, box ended before the live bar). Their rows are dimmed in the tree.
  It updates by itself on every tick and when a new candle opens, so boxes hide and show on their
  own. The number next to the tick box is how many boxes could break now. A box that has just
  fired (glowing) is never hidden. Boxes with alerts OFF and other drawings are not touched.
  Untick it and every box goes back to the way you had it (your own eye / hide settings).

SHORTCUTS
  Alt+T Trend Line   Alt+H Horizontal Line   Alt+V Vertical Line
  Alt+R Rectangle    Alt+F Fib Retracement    Alt+P Fixed Range Volume Profile
  Delete  remove selected     Esc  cancel / back to Cursor     Ctrl+Z  undo

NOTES
  - Time zone conversion uses the broker offset sent by the EA; daily+ candles show the
    broker date unchanged.
  - Drawings: %APPDATA%\MT5Chart\drawings.txt   Settings: %APPDATA%\MT5Chart\settings.txt
  - If Windows SmartScreen warns about MT5Chart.exe, run build.bat to build your own copy.

IF MT5Chart.exe DOES NOT OPEN
  1. Extract the zip first (do not run it from inside the zip).
  2. Right-click MT5Chart.exe > Properties > tick "Unblock" > OK (files from the
     internet are blocked by Windows). Also check your antivirus did not quarantine it.
  3. Double-click build.bat. It builds a fresh MT5Chart.exe on YOUR PC with Windows'
     own compiler, then starts it. This fixes most problems.
  4. If an error window appears, or a file named MT5Chart_error.txt shows up in
     %TEMP% (type %TEMP% in the Explorer address bar), send me its contents.
  Needs Windows 10/11 (or .NET Framework 4.x). 
