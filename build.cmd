@echo off
rem Builds bin\JobfulGamer.exe with the C# compiler that ships with Windows (.NET Framework 4).
setlocal
cd /d "%~dp0"
if not exist bin mkdir bin
rem "build.cmd test" builds bin\JobfulGamerTest.exe, a copy with its own service, folder and registry keys (see test\self-repair.ps1).
set NAME=JobfulGamer
set EXTRA=
if /i "%~1"=="test" set NAME=JobfulGamerTest
if /i "%~1"=="test" set EXTRA=/define:TESTCOPY
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:winexe /platform:anycpu %EXTRA% ^
  /out:bin\%NAME%.exe /win32icon:assets\JobfulGamer.ico ^
  /r:System.ServiceProcess.dll /r:"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll ^
  src\*.cs
exit /b %errorlevel%
