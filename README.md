# Trading — MT5Chart Kit

Standalone Windows chart app for MetaTrader 5, taken into this repo from
`MT5Chart_Kit (2).zip` (extracted on 2026-12-21; the zip remains on `main`
in commit `cc9f2b2`).

No Python and no third-party libraries: WinForms/C# on .NET Framework 4.x,
fed live candles by an MT5 Expert Advisor over a local TCP socket.

## Layout

```
MT5Chart_Kit/
  MT5Chart.exe        Prebuilt app (Windows, double-click to run)
  MT5Chart.cs         Full source — single-file WinForms app (~1,890 lines)
  build.bat           Rebuilds MT5Chart.exe with csc.exe from .NET Framework 4
  README.txt          Original kit readme: full usage, tools, shortcuts, Create Box boxes
  MT5/
    ChartFeed.mq5     EA (v1.20) that streams candles to the app
    BoxMirror.mq5     EA for a second MT5 (same PC): mirrors shown Create Box boxes onto its chart
```

Start with [`MT5Chart_Kit/README.txt`](MT5Chart_Kit/README.txt) for setup and
using the app (drawing tools, volume profile, Create Box, Possible
breaks, Object Tree, shortcuts, troubleshooting).

## Quick start (Windows)

1. MT5: **Tools → Options → Expert Advisors** → tick
   *Allow WebRequest for listed URL* and add `127.0.0.1`.
2. Copy `MT5Chart_Kit\MT5\ChartFeed.mq5` into `MQL5\Experts` in your MT5 data
   folder, open it in MetaEditor and press **F7** to compile.
3. Run `MT5Chart_Kit\MT5Chart.exe` (status: “Waiting for EA…”).
4. Drag the **ChartFeed** EA onto any MT5 chart → the app shows
   “Connected to EA” (green).

Keep MT5 running with the EA attached — it is the data source.

## Build

On Windows 10/11 with .NET Framework 4.x, run `MT5Chart_Kit\build.bat`.
It compiles `MT5Chart.cs` with the framework's `csc.exe` (`/target:winexe`,
referencing only `System.Windows.Forms` and `System.Drawing`) and starts the
fresh `MT5Chart.exe`. No installs needed.

If Windows SmartScreen warns about the bundled exe, either unblock the file
(Properties → Unblock) or rebuild your own copy with `build.bat`.

## How it works

- The app listens on **`127.0.0.1:9090` only** (loopback `TcpListener`).
  The ChartFeed EA connects to it and streams plain-text, pipe-delimited lines:
  - EA → app: `L` symbol list, `S` subscription header, `Z` broker UTC offset,
    `K` tick size, `H` history bars, `B` live bars, `T` bid/ask,
    `PS`/`P`/`PE` lower-timeframe bars for volume profiles, `E` end of history.
  - App → EA: `SUB|symbol|timeframe`, `PROF|id|symbol|tfSec|from|to`.
- Volume profiles use lower-timeframe data from the EA (first of
  M1, M5, M15, M30, H1, H4, D1 with under 5,000 bars in the range), like TradingView.
- **Mirror to a second MT5 (same PC):** the app publishes its currently shown
  Create Box boxes to MT5's shared Common folder
  (`%APPDATA%\MetaQuotes\Terminal\Common\Files\MT5ChartBoxes.txt`). The
  `BoxMirror` EA on a second terminal (same symbol name) draws them live as
  rectangles with an `UP … DN …` label of the price change still needed to break,
  shifted by the EA-menu inputs `InpUpPriceChange` (added to the high) and
  `InpDownPriceChange` (subtracted from the low). When a box hides in the app it
  leaves the file and is deleted on the second MT5 too. With *Possible breaks*
  ticked, only possible-break boxes mirror.
- User data stays local: settings and drawings in
  `%APPDATA%\MT5Chart\settings.txt` / `drawings.txt`; errors also go to
  `%TEMP%\MT5Chart_error.txt`.

## Intake verification (2026-12-21)

- Source files extracted from the zip and checked: braces balanced,
  no external URLs, no process spawning, no registry access, network bound
  to loopback only, file writes limited to the paths above.
- Bundled `MT5Chart.exe` is a .NET (WinForms) binary whose UI strings match
  the source as delivered (e.g. “Waiting for EA…”, “Create Box”, “Possible breaks”).
  Note: the trigger (alert firing) was later removed from the source and the
  second-MT5 mirror was added afterwards — the bundled exe predates both changes,
  so rebuild with `build.bat` to get current behavior.
  Old `drawings.txt` files still load; boxes saved with alerts off now simply take
  part in Possible breaks like every Create Box.
- SHA-256:
  - zip: `18e5b6e62c8a02187e33d393903d4f9fdee947284a3cd9c2fe4a32afa91ab72a`
  - `MT5Chart.exe`: `2bd4845b6fcc582a9d0403f051f9565b5153e9c429ee0f7e0f48ad63066b5f00`
  - `MT5Chart.cs`: `3f177b629e887d1ac24e414e7ea82893336f52bf6131f8947adf2d0519ef07f7`

Note: this is a Windows-only WinForms + MT5 project, so it cannot be built or
run in a Linux sandbox — build/verify on Windows with `build.bat` and MT5.
