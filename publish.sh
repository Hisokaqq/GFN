#!/usr/bin/env bash
set -euo pipefail

export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$HOME/.dotnet:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

echo "Building OpenGFN and OpenGFN.Updater (Release x64)..."
dotnet build OpenGFN/OpenGFN.csproj -c Release -p:Platform=x64
dotnet build OpenGFN.Updater/OpenGFN.Updater.csproj -c Release -p:Platform=x64

mkdir -p dist
if [[ -f "OpenGFN/bin/x64/Release/net48/OpenGFN.exe" ]]; then
  cp "OpenGFN/bin/x64/Release/net48/OpenGFN.exe" "dist/OpenGFN.exe"
else
  cp "OpenGFN/bin/Release/net48/OpenGFN.exe" "dist/OpenGFN.exe"
fi

if [[ -f "OpenGFN.Updater/bin/x64/Release/net48/OpenGFNUpdater.exe" ]]; then
  cp "OpenGFN.Updater/bin/x64/Release/net48/OpenGFNUpdater.exe" "dist/OpenGFNUpdater.exe"
else
  cp "OpenGFN.Updater/bin/Release/net48/OpenGFNUpdater.exe" "dist/OpenGFNUpdater.exe"
fi

echo ""
echo "Done! Output binaries in dist/:"
ls -lh dist/
