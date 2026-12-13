# GFN Unchained — Project Guidelines & Architecture

**GFN Unchained** is a zero-NuGet-dependency **.NET Framework 4.8 (x64)** desktop environment, persistence layer, and Control Hub for **NVIDIA GeForce NOW "Install-to-Play"** Windows x64 VMs.

- **Repository:** `https://github.com/Hisokaqq/GFN` (`main` branch)
- **Live Releases:** `https://github.com/Hisokaqq/GFN/releases/latest`
- **GFN Entry Point:** Installed once on GFN by replacing `C:\Program Files (x86)\Steam\steamapps\common\cr4ckr\CutieCafe.Cr4ckr.exe` with the updater. Launching `cr4ckr` auto-updates from GitHub (`NoCache`/`NoStore`) — pushing to `main` deploys automatically.
- **GFN Workspace:** `I:\Apps\GFNUnchained` (auto-migrates legacy `I:\Apps\OpenGFN`), log `gfn-unchained.log`, user custom apps `custom-apps.json`, mutex `Local\GFNUnchained_SingleInstance`, hold `DEL` at boot for Recovery Mode.
- **Branding:** All user-facing UI, logs, console titles, shortcuts, and wallpapers must use **GFN Unchained** branding (by `Hisokaqq`) — never `SalsaNOW` or `OpenGFN` in visible UI.

## Solution Layout
- `OpenGFN/OpenGFN.csproj` → Main launcher & 4-page Control Hub (`AssemblyName=GFNUnchained`, `net48`, `x64`, embedded `Assets/GFNUnchained.ico`).
- `OpenGFN.Updater/OpenGFN.Updater.csproj` → Bootstrapper (`AssemblyName=GFNUnchainedUpdater`, `net48`, `x64`).
- `OpenGFN.Tests/OpenGFN.Tests.csproj` → xUnit test suite (`net11.0`, local macOS verification).
- `manifests/` → `apps.json` (14 desktop apps), `silent-apps.json` (`Powershell`, `Open-Shell`, `SetUserFTA`), `desktop.json` (`Zxplorer`), `gamesaves.json`, `registry.json` (6 `HKCU` hives synced every 5s).
- `assets/wallpaper.jpg` → Signature 16:9 dark obsidian/emerald wallpaper served from `raw.githubusercontent.com/Hisokaqq/GFN/main/assets/wallpaper.jpg`.
- `.github/workflows/build-and-release.yml` → Builds only the two `net48` `.csproj` files on `windows-latest` (CI has `.NET 9`, so `net11.0` tests are skipped on CI), stamps `1.1.$GITHUB_RUN_NUMBER`, and publishes a rolling `latest` release on push to `main`.

## Build, Test & Deploy (macOS)
Ensure Homebrew tools are on `PATH` (`/opt/homebrew/bin` provides `dotnet` and `gh`):

```bash
export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
./publish.sh
dotnet test OpenGFN.Tests/OpenGFN.Tests.csproj --verbosity minimal
```

- **Zero NuGet packages:** Keep both `net48` projects BCL + WinForms + `System.Runtime.Serialization` + Win32 P/Invoke only.
- **Verify manifest URLs:** Every URL in `manifests/*.json` must be a verified `HTTP 200` portable `.zip`/`.exe` (never `.msi`); check with `curl -I` before committing.
- **Keep legacy release aliases:** Always upload `OpenGFN.exe` and `OpenGFNUpdater.exe` alongside `GFNUnchained.exe` and `GFNUnchainedUpdater.exe` in `.github/workflows/build-and-release.yml` so existing `cr4ckr` installs auto-update seamlessly.
- **Docs-only commits:** Include `[skip ci]` in the commit message when not changing binaries/manifests to avoid unnecessary release bumps.

## Critical GeForce NOW VM & WinForms Constraints
1. **Standard non-admin user only:** Never require UAC elevation or write to `HKLM`. Kernel anti-cheat games (EAC/BattlEye) cannot run; `SessionGuard` blocks EAC procs and guards Steam `localconfig.vdf` against `"LaunchOptions"` bricks.
2. **Blocked Windows inbox binaries:** GFN AppLocker/GPO blocks `notepad.exe`, `powershell.exe`, and `explorer.exe` folder browsing (`Access is denied`). Always use portable **Explorer++** (fallback PeaZip), portable **Notepad++** (or built-in WinForms dialogs), and **PowerShell 7 (`pwsh.exe`)**.
3. **Hidden console GUI mode (`--settings` / `--hub`):** Because `GFNUnchained.exe` is a console-subsystem binary, `--settings` mode must call `FreeConsole()` before showing `SettingsForm` so child console apps (`pwsh.exe`, `cmd.exe`) open a visible console instead of inheriting the hidden one.
4. **Steam Detach safety:** Never call `FreeLibrary("GameOverlayRenderer64.dll")` (causes `0xC0000005` because inline hooks remain in `kernel32`/`ntdll`; restore `CreateProcess*` prologues instead). Never strip `STEAM*` / shader-cache env vars from the launcher's own process — scrub only child `ProcessStartInfo` instances via `SteamDetach.StartClean`.
5. **Persistent storage (with GFN Persistent Storage add-on):**
   - **Persisted natively by GFN:** `I:\` (entire drive), `C:\Users\kiosk\Documents`, `C:\Users\kiosk\AppData` (all of `AppData`), and `C:\Users\kiosk\Saved Games` (close sessions via **Start → Shutdown Session** so profile paths flush cleanly).
   - **Persisted by GFN Unchained (`mklink /J` in `GameSavesManager.cs`):** `C:\Users\Public\Documents` (after closing `NvContainerWindowClass` to release its lock) and `C:\Program Files (x86)\Steam\steam\games` → `I:\Apps\GFNUnchained\Game Saves\`.
   - **`.lnk` stripping quirk:** GFN wipes raw `.lnk` files on `I:\` across sessions; `ShortcutSync` stores them as `.lnk.bak` / `.url.bak` and restores them on boot.
6. **Desktop shell, icons & wallpaper traps:**
   - `Zxplorer-portable` (`StartDesktop.exe`) can override wallpaper during init; `DesktopManager` strips legacy `Salsa`/`WallpaperWin11` files from `Zxplorer` and re-applies `assets/wallpaper.jpg` at 2.5s, 6s, and 12s.
   - Stale shortcuts cause blank icons; `AppInstaller` validates `IShellLinkW.GetPath`, sets explicit `IconLocation`, syncs via `ShortcutSync`, and notifies shell with `SHChangeNotify(SHCNE_ASSOCCHANGED)`.
7. **Serialization & WinForms UI quirks:**
   - `DataContractJsonSerializer` bypasses constructors and field initializers; set all non-zero/non-false defaults in `[OnDeserializing]` and bump `SettingsSchemaVersion` when adding new default-true flags.
   - In `SettingsForm.cs`, escape literal `&` as `&&` in WinForms labels/buttons so characters aren't swallowed as mnemonic accelerators.
