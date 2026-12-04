@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "APP=%~dp0osmo_win\bin\Release\net10.0-windows\OsmoWin.exe"
if not exist "%~dp0osmo_stream\bin\udt_cam.exe" (
  echo Missing UDT video receiver. See the repository README.
  goto fail
)
if not exist "%APP%" (
  where dotnet >nul 2>&1 || goto sdk
  dotnet build "%~dp0osmo_win\OsmoWin.csproj" -c Release || goto sdk
)
where dotnet >nul 2>&1 || goto sdk
 dotnet --list-runtimes | findstr /B /C:"Microsoft.WindowsDesktop.App 10." >nul || goto sdk
start "" /D "%~dp0" "%APP%"
if errorlevel 1 goto fail
popd
exit /b 0
:sdk
echo Install .NET 10 Desktop Runtime to run, or .NET 10 SDK to build.
:fail
popd
pause
exit /b 1
