@echo off
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0workshop\publish_workshop.ps1"
echo.
pause
