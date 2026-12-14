@echo off
setlocal
rem Copy Keelson off removable or exFAT media onto this PC's temp folder, then start it.
rem A single-file exe can exit with no window when Windows cannot map or extract it from the USB stick.
set "DEST=%TEMP%\KeelsonLaunch"
set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%TEMP%\KeelsonBundle"
mkdir "%DEST%" 2>nul
mkdir "%DOTNET_BUNDLE_EXTRACT_BASE_DIR%" 2>nul
copy /Y "%~dp0Keelson.exe" "%DEST%\Keelson.exe" >nul
if errorlevel 1 (
  echo Keelson could not copy itself to %DEST%.
  echo Check that this PC's temp folder is writable, then run this file again.
  pause
  exit /b 1
)
start "" "%DEST%\Keelson.exe" %*
