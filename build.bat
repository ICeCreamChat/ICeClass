@echo off
setlocal
cd /d "%~dp0"

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-classroom.ps1"
if errorlevel 1 (
  echo.
  echo Build failed. Read the error above.
  if /i not "%ICECLASS_NO_PAUSE%"=="1" pause
  exit /b 1
)

echo.
echo Build succeeded:
echo   %CD%\dist\receiver\ICeClass.exe
echo This EXE is the update core, not the full classroom kit.
echo Distribute the verified classroom-offline ZIP including Resources.
if /i not "%ICECLASS_NO_PAUSE%"=="1" pause
