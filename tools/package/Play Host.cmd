@echo off
setlocal
title Sea of Stars Online - Host
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0launch.ps1" -Mode Host
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" pause
exit /b %RC%
