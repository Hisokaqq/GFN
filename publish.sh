#!/usr/bin/env bash
set -euo pipefail

export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$HOME/.dotnet:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

echo "Building OpenGFN and OpenGFN.Updater (Release x64)..."
dotnet build OpenGFN/OpenGFN.csproj -c Release -p:Platform=x64
dotnet build OpenGFN.Updater/OpenGFN.Updater.csproj -c Release -p:Platform=x64

mkdir -p dist
if [[ -f "OpenGFN/bin/x64/Release/net48/GFNUnchained.exe" ]]; then
  cp "OpenGFN/bin/x64/Release/net48/GFNUnchained.exe" "dist/GFNUnchained.exe"
else
  cp "OpenGFN/bin/Release/net48/GFNUnchained.exe" "dist/GFNUnchained.exe"
fi

if [[ -f "OpenGFN.Updater/bin/x64/Release/net48/GFNUnchainedUpdater.exe" ]]; then
  cp "OpenGFN.Updater/bin/x64/Release/net48/GFNUnchainedUpdater.exe" "dist/GFNUnchainedUpdater.exe"
else
  cp "OpenGFN.Updater/bin/Release/net48/GFNUnchainedUpdater.exe" "dist/GFNUnchainedUpdater.exe"
fi

cp "dist/GFNUnchained.exe" "dist/OpenGFN.exe"
cp "dist/GFNUnchainedUpdater.exe" "dist/OpenGFNUpdater.exe"

echo ""
echo "Done! Output binaries in dist/:"
ls -lh dist/
