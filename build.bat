@echo off
rem Build InsertCapture.exe with the .NET Framework compiler that ships with Windows.
rem   build.bat        build InsertCapture.exe
rem   build.bat test   build and run the automated tests
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
set REFS=/r:System.Windows.Forms.dll /r:System.Drawing.dll
set OPTS=/nologo /codepage:65001 /optimize+ /platform:anycpu

if /i "%~1"=="test" goto test

"%CSC%" %OPTS% /target:winexe /win32icon:assets\app.ico /out:InsertCapture.exe %REFS% src\InsertCapture.cs
if errorlevel 1 (echo Build failed & exit /b 1)
echo Build OK: InsertCapture.exe
exit /b 0

:test
if not exist build mkdir build
"%CSC%" %OPTS% /target:exe /main:InsertCapture.Tests.HotkeyTests /out:build\Tests.exe %REFS% src\InsertCapture.cs tests\HotkeyTests.cs
if errorlevel 1 (echo Test build failed & exit /b 1)
build\Tests.exe
exit /b %errorlevel%
