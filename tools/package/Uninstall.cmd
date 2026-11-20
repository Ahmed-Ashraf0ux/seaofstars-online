@echo off
setlocal
title Sea of Stars Online - Uninstall
echo Sea of Stars Online - uninstall
echo.
echo Removes the Sea of Stars Online plugin. BepInEx itself is left in place.
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" -Uninstall
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" echo Uninstall FAILED ^(exit %RC%^). The messages above say why.
echo.
pause
exit /b %RC%
