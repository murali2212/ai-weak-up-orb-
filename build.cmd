@echo off
rem Rebuilds OrbPopup.exe with the compiler built into Windows. Exit the orb before running this.
cd /d "%~dp0"
set "NET=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
"%NET%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /win32manifest:app.manifest /lib:"%NET%\WPF" /r:System.Speech.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:OrbPopup.exe OrbPopup.cs
if errorlevel 1 (echo Build failed.) else (echo Built OrbPopup.exe)
