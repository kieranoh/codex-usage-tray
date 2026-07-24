@echo off
chcp 65001 >nul
setlocal

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
set "exit_code=%errorlevel%"

echo.
if not "%exit_code%"=="0" (
  echo Setup failed.
)
pause
exit /b %exit_code%
