@echo off
setlocal
title Sea of Stars Online - Join
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0launch.ps1" -Mode Join
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" pause
exit /b %RC%
