@echo off
setlocal
cd /d "%~dp0"

set PORT=5000

echo ================================================
echo   WindowShare - LAN file sharing
echo ================================================
echo.

rem Quiet down per-request logging so the URL banner below stays visible
set "Logging__LogLevel__Default=Warning"
set "Logging__LogLevel__Microsoft.AspNetCore=Warning"

rem Open this PC's browser to the app a few seconds after it starts
start "" /min cmd /c "timeout /t 3 /nobreak >nul && start http://localhost:%PORT%/"

dotnet run --project src\WindowShare.Web -c Release -- --port %PORT%

endlocal
