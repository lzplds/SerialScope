@echo off
setlocal
cd /d "%~dp0"

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo [错误] 未找到 .NET Framework 编译器 csc.exe
  pause
  exit /b 1
)

"%CSC%" /nologo /target:winexe /optimize+ /out:SerialScope.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  Program.cs MainForm.cs NativeSerial.cs SerialWorker.cs RuleEngine.cs DemoData.cs WaveformView.cs Diagnostics.cs

if errorlevel 1 (
  echo.
  echo [编译失败]
  pause
  exit /b 1
)
echo.
echo [编译成功] 已生成 SerialScope.exe
pause
