@echo off
setlocal
echo Building OpenGFN and OpenGFN.Updater (Release x64)...
dotnet build OpenGFN\OpenGFN.csproj -c Release -p:Platform=x64
if errorlevel 1 exit /b 1

dotnet build OpenGFN.Updater\OpenGFN.Updater.csproj -c Release -p:Platform=x64
if errorlevel 1 exit /b 1

if not exist dist mkdir dist
if exist "OpenGFN\bin\x64\Release\net48\GFNUnchained.exe" (
    copy /Y "OpenGFN\bin\x64\Release\net48\GFNUnchained.exe" "dist\GFNUnchained.exe"
) else (
    copy /Y "OpenGFN\bin\Release\net48\GFNUnchained.exe" "dist\GFNUnchained.exe"
)

if exist "OpenGFN.Updater\bin\x64\Release\net48\GFNUnchainedUpdater.exe" (
    copy /Y "OpenGFN.Updater\bin\x64\Release\net48\GFNUnchainedUpdater.exe" "dist\GFNUnchainedUpdater.exe"
) else (
    copy /Y "OpenGFN.Updater\bin\Release\net48\GFNUnchainedUpdater.exe" "dist\GFNUnchainedUpdater.exe"
)

copy /Y "dist\GFNUnchained.exe" "dist\OpenGFN.exe"
copy /Y "dist\GFNUnchainedUpdater.exe" "dist\OpenGFNUpdater.exe"

echo.
echo Done! Output binaries are in dist\:
dir /B dist\
