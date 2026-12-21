@echo off
rem Rebuilds MT5Chart.exe from MT5Chart.cs using the C# compiler built into Windows.
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo .NET Framework 4 compiler not found. Install .NET Framework 4.8 from Microsoft.
  pause
  exit /b 1
)
"%CSC%" /nologo /target:winexe /out:MT5Chart.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll MT5Chart.cs
if errorlevel 1 ( echo BUILD FAILED & pause & exit /b 1 )
echo Build OK - starting MT5Chart.exe
start "" MT5Chart.exe
