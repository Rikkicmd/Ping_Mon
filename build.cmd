@echo off
rem Builds PingMonitor.exe with the C# compiler included in Windows (.NET Framework 4.x).
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize /win32manifest:app.manifest /out:PingMonitor.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll PingMonitor.cs AssemblyInfo.cs
if errorlevel 1 (echo Build failed.) else (echo Built PingMonitor.exe)
pause
