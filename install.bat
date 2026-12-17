@echo off
rem VERA installer: asks for the port, then runs install.ps1. Double-click it, or run it from a command prompt.
rem Extra arguments are handed on to install.ps1 (for example -InstallDir, -NoShortcuts, -NoStart).
setlocal EnableExtensions
title VERA installer

echo ==================================================================
echo   VERA - Virtual Email Routing Assistant: installer
echo ==================================================================
echo   Installs VERA for your Windows user and starts it with Windows.
echo   No administrator rights are needed. You need the .NET SDK and,
echo   for your real mailbox, classic Outlook.
echo.

rem ASP.NET's own default port is 5000 and often taken, so VERA starts looking at 5085.
set "DEFAULT_PORT=5085"
for /f "delims=" %%P in ('powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\check-port.ps1" -FindFree 5085 ^<nul') do set "DEFAULT_PORT=%%P"

:ask
set "PORT="
set /p "PORT=Port for VERA's page [%DEFAULT_PORT%]: "
if "%PORT%"=="" set "PORT=%DEFAULT_PORT%"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\check-port.ps1" -Port "%PORT%" <nul
set "STATE=%ERRORLEVEL%"
if "%STATE%"=="2" ( echo   Please enter a number between 1024 and 65535. & goto ask )
if "%STATE%"=="3" ( echo   Port %PORT% is already used by another program. Please choose another one. & goto ask )
if "%STATE%"=="1" echo   Port %PORT% is used by an installed VERA: it will be stopped and replaced.

echo.
echo Installing on http://127.0.0.1:%PORT%/ ...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Port %PORT% %* <nul
set "RESULT=%ERRORLEVEL%"
echo.
if not "%RESULT%"=="0" echo The installation did not finish (exit code %RESULT%). Read the messages above.
if "%VERA_NO_PAUSE%"=="" pause
exit /b %RESULT%
