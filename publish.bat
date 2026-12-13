@echo off
setlocal
echo Building OpenGFN and OpenGFN.Updater (Release x64)...
dotnet build OpenGFN\OpenGFN.csproj -c Release -p:Platform=x64
if errorlevel 1 exit /b 1

dotnet build OpenGFN.Updater\OpenGFN.Updater.csproj -c Release -p:Platform=x64
if errorlevel 1 exit /b 1

if not exist dist mkdir dist
if exist "OpenGFN\bin\x64\Release\net48\OpenGFN.exe" (
    copy /Y "OpenGFN\bin\x64\Release\net48\OpenGFN.exe" "dist\OpenGFN.exe"
) else (
    copy /Y "OpenGFN\bin\Release\net48\OpenGFN.exe" "dist\OpenGFN.exe"
)

if exist "OpenGFN.Updater\bin\x64\Release\net48\OpenGFNUpdater.exe" (
    copy /Y "OpenGFN.Updater\bin\x64\Release\net48\OpenGFNUpdater.exe" "dist\OpenGFNUpdater.exe"
) else (
    copy /Y "OpenGFN.Updater\bin\Release\net48\OpenGFNUpdater.exe" "dist\OpenGFNUpdater.exe"
)

echo.
echo Done! Output binaries are in dist\:
dir /B dist\
