@echo off
setlocal
title WindowShare
cd /d "%~dp0"

echo ================================================
echo   WindowShare - LAN file sharing
echo   Close this window to stop sharing.
echo ================================================
echo.

rem Quiet down per-request logging so the addresses below stay visible
set "Logging__LogLevel__Default=Warning"
set "Logging__LogLevel__Microsoft.AspNetCore=Warning"

rem The published folder holds the exe next to this file; the source folder builds and runs instead
if exist WindowShare.Web.exe (
    set "RUN=.\WindowShare.Web.exe"
) else (
    set "RUN=dotnet run --project src\WindowShare.Web -c Release --"
    rem "where" goes first because a missing command inside a pipe ends the whole script silently
    (where dotnet && dotnet --list-sdks | findstr /r "^1[1-9]\.") >nul 2>nul
    if errorlevel 1 (
        echo WindowShare needs the .NET 11 SDK to run from source. Install it from
        echo   https://dotnet.microsoft.com/download/dotnet/11.0
        echo and then start this file again.
        echo.
        pause
        exit /b 1
    )
    echo Building, this can take a minute the first time...
)

%RUN% --port 5000 --open %*
set "CODE=%errorlevel%"

rem -1073741510 is how Windows reports a program ended by Ctrl+C
if %CODE% equ 0 exit /b 0
if %CODE% equ -1073741510 exit /b 0

echo.
echo WindowShare stopped because of a problem. The message above says what went wrong.
echo.
pause
exit /b %CODE%
