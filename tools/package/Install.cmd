@echo off
setlocal
title Sea of Stars Online - Install
echo Sea of Stars Online - installer
echo.
echo This installs BepInEx 6 and the Sea of Stars Online plugin into your Sea of Stars folder.
echo It finds a Steam install automatically; if it cannot, type the folder path when asked.
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" (
  echo Installation FAILED ^(exit %RC%^). The messages above say why.
) else (
  echo Installed. Start the game with "Play Host.cmd" or "Play Join.cmd".
)
echo.
pause
exit /b %RC%
