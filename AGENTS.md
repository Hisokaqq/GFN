# GFN Unchained — Project Guidelines & Architecture

**GFN Unchained** is a zero-NuGet-dependency **.NET Framework 4.8 (x64)** desktop environment, persistence layer, and session control hub built for **NVIDIA GeForce NOW "Install-to-Play"** Windows x64 VMs.

- **Repository:** `https://github.com/Hisokaqq/GFN` (`main` branch)
- **Live Releases:** `https://github.com/Hisokaqq/GFN/releases/latest`
- **Branding:** All user-facing UI, logs, console titles, desktop shortcuts, and wallpapers must use **GFN Unchained** branding (by `Hisokaqq`).

## Solution Layout
- `OpenGFN/OpenGFN.csproj` → Main launcher & Control Hub (`AssemblyName=GFNUnchained`, `net48`, `x64`, embedded `Assets/GFNUnchained.ico`).
- `OpenGFN.Updater/OpenGFN.Updater.csproj` → Tiny bootstrapper installed as `CutieCafe.Cr4ckr.exe` on GeForce NOW (`AssemblyName=GFNUnchainedUpdater`, `net48`, `x64`).
- `OpenGFN.Tests/OpenGFN.Tests.csproj` → xUnit test suite (`net11.0`, local macOS verification).
- `manifests/` → JSON manifests for desktop apps (`apps.json`), silent tools (`silent-apps.json`), custom shell (`desktop.json`), game save junctions (`gamesaves.json`), and registry persistence (`registry.json`).
- `assets/wallpaper.jpg` → Signature 16:9 dark obsidian/emerald wallpaper fetched from `raw.githubusercontent.com/Hisokaqq/GFN/main/assets/wallpaper.jpg`.
- `.github/workflows/build-and-release.yml` → Automatically builds both `net48` projects on `windows-latest` and publishes a rolling `latest` release on every push to `main`.

## Build, Test & Deploy (macOS)
Ensure Homebrew tools are on `PATH` (`/opt/homebrew/bin` provides `dotnet` and `gh`):

```bash
export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
./publish.sh
dotnet test OpenGFN.Tests/OpenGFN.Tests.csproj --verbosity minimal
```

- Pushing to `main` triggers GitHub Actions (`gh run watch`) to compile and publish `GFNUnchained.exe` and `GFNUnchainedUpdater.exe`.
- **Keep legacy release asset aliases:** Always preserve the `OpenGFN.exe` and `OpenGFNUpdater.exe` aliases in `.github/workflows/build-and-release.yml` so existing GeForce NOW `cr4ckr` installs auto-update seamlessly without redoing the Steam Overlay setup.

## Critical GeForce NOW VM Constraints
1. **Standard non-admin user only:** Never require UAC elevation or write to `HKLM`.
2. **Blocked Windows inbox binaries:** GeForce NOW AppLocker/GPO blocks `notepad.exe`, `powershell.exe`, and `explorer.exe` folder browsing (`Access is denied`). Always use portable **Explorer++** (fallback PeaZip), portable **Notepad++** (or built-in WinForms dialogs), and **PowerShell 7 (`pwsh.exe`)**.
3. **Hidden console GUI mode (`--settings` / `--hub`):** Because `GFNUnchained.exe` is a console-subsystem binary, `--settings` mode must call `FreeConsole()` before showing `SettingsForm` so child console apps like `pwsh.exe` open a visible console window instead of inheriting the hidden console.
4. **Steam Detach safety:** Never call `FreeLibrary("GameOverlayRenderer64.dll")` (causes `0xC0000005` because inline hooks remain patched in `kernel32`/`ntdll`), and never strip `STEAM*` / shader-cache environment variables from the host process itself — scrub only child `ProcessStartInfo` instances via `SteamDetach.StartClean`.
5. **Persistent storage (with GFN Persistent Storage add-on):**
   - **Persisted natively by GFN:** `I:\` (entire drive), `C:\Users\kiosk\Documents`, `C:\Users\kiosk\AppData` (all of `AppData`), and `C:\Users\kiosk\Saved Games` (sessions should be closed cleanly via Start → Shutdown Session so profile paths flush).
   - **Persisted by GFN Unchained via `mklink /J` (`GameSavesManager.cs` / `manifests/gamesaves.json`):** `C:\Users\Public\Documents` (after closing `NvContainerWindowClass` to release its lock) and `C:\Program Files (x86)\Steam\steam\games` → junctioned into `I:\Apps\GFNUnchained\Game Saves\`.
   - **`.lnk` stripping quirk:** GeForce NOW wipes raw `.lnk` files on `I:\` across sessions; `ShortcutSync` stores them as `.lnk.bak` / `.url.bak` and restores them on boot.
6. **`DataContractJsonSerializer` defaults:** Deserialization bypasses constructors and field initializers; set all non-zero/non-false defaults in `[OnDeserializing]` and bump `SettingsSchemaVersion` when adding new default-true flags.
