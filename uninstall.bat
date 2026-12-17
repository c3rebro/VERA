@echo off
rem Removes the installed VERA (program and shortcuts). Your data is left in place.
setlocal EnableExtensions
title VERA uninstaller
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
set "RESULT=%ERRORLEVEL%"
echo.
if "%VERA_NO_PAUSE%"=="" pause
exit /b %RESULT%
