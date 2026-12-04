@echo off
rem Starts the interactive 4TS CTI setup with administrator rights (machine-wide configuration).
net session >nul 2>&1
if errorlevel 1 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
"%~dp0vodia-cti.exe" setup
echo.
pause
