@echo off
rem Builds hourware.exe with the C# compiler that comes with Windows. Nothing to install.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" -nologo -target:winexe -platform:x64 -optimize+ -warnaserror+ ^
  -out:hourware.exe -win32icon:src\hourware.ico -win32manifest:src\app.manifest -resource:src\hourware.ico,hourware.ico ^
  -r:System.dll,System.Drawing.dll,System.Windows.Forms.dll src\*.cs
if errorlevel 1 (echo Build failed. If hourware is running, quit it from the tray first. & exit /b 1)
echo Built hourware.exe
