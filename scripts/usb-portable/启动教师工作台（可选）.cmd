@echo off
setlocal DisableDelayedExpansion
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "%~dp0App\portable.ps1" -Action Desktop
set "ICeClassExit=%errorlevel%"
pause
exit /b %ICeClassExit%
