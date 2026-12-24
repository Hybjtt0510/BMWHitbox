@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
echo ============================================
echo  BMWHitbox v0.852 - one click installer
echo  Keep this window open until it stops.
echo ============================================
echo.
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install.ps1" %*
echo.
echo ============================================
echo  Finished. Read the messages above.
echo  If there is an error, screenshot this window.
echo ============================================
pause
