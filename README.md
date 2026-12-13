# OpenGFN

A full-parity, open-source, zero-NuGet-dependency **.NET Framework 4.8 (x64)** desktop environment and session persistence suite for **NVIDIA GeForce NOW Install-to-Play** sessions.

## Complete Feature & App Parity with SalsaNOW
- **All 14 Preinstalled Desktop Apps (`manifests/apps.json` + built-in fallback):**
  `System Informer`, `Explorer++`, `7-Zip`, `Notepad++`, `FDM`, `Roblox Cursor Fix`, `GameManager`, `PeaZip File Explorer Archiver`, `CloudStore`, `NVIDIA Profile Inspector`, `Waterfox`, `EZManifest`, `Heroic Launcher Epic Games Alternative`, and `SalsaSteam 64-bit` (`SalsaSteamStartup.exe`).
- **Silent Background Tools & Desktop Shell (`manifests/silent-apps.json` & `manifests/desktop.json`):**
  - **PowerShell 7 (`pwsh`)** + automatic **.NET 6.0–10.0 WindowsDesktop & ASP.NET Runtimes** (`DotNetInstaller`) registered into `HKCU\Environment` (`DOTNET_ROOT`, `POWERSHELL_ROOT`, `Path`).
  - **Open-Shell (`StartMenu.exe`)** + **Zxplorer (`StartDesktop.exe`)** custom desktop shell & watchdog with classic Windows 10 right-click context menus and dark mode.
  - **SetUserFTA** non-admin user-level file associations (`.txt`/`.json`/`.xml`/`.ini`/`.cfg`/`.log`/`.vdf` → Notepad++; `.zip`/`.7z`/`.rar`/`.tar`/`.gz` → PeaZip).
- **64-bit Steam (`SalsaSteamManager`):** Installs and PE-validates `SalsaSteamStartup.exe`, places `SalsaSteam 64-bit` on the Desktop, launches 64-bit Steam when enabled (for CS2, Deadlock, Denuvo), and cleanly reverts `HKCU\Software\Valve\Steam` to 32-bit Steam when toggled off.
- **Built-In Native Global Session Hotkeys (`HotkeyService`):** Replaces 4 external helper binaries with an in-process Win32 low-level keyboard hook:
  - `Ctrl + F4` → Close active window (`Alt + F4` replacement)
  - `Ctrl + L` → Show / Toggle Desktop (`Win + D` replacement)
  - `Ctrl + Tab` → Switch top-level window (`Alt + Tab` replacement)
  - `Ctrl + Win` → Open Start Menu (`Win` key replacement)
- **NVIDIA NVAPI Max Performance (`NvidiaManager`):** Configures global GPU driver profile (`nvapi64.dll` DRS) to **Prefer Maximum Performance**.
- **Game Save NTFS Directory Junctions (`GameSavesManager`):** Redirects `C:\Users\Public\Documents` and `C:\Program Files (x86)\Steam\steam\games` to `I:\Apps\OpenGFN\Game Saves\` via `mklink /J` (releasing `NvContainerWindowClass` locks and cleaning `DXCache` bloat).
- **Session Protection Guards (`SessionGuard`):**
  - **Easy Anti-Cheat (`EAC`) Blocker:** Terminates kernel EAC processes before they shut down the GFN VM.
  - **Brick Prevention Watcher:** Monitors `Steam\userdata\**\localconfig.vdf` and strips `"LaunchOptions"` configs that brick GFN launches.
- **Registry, Shortcut & Startup Persistence:**
  - **Registry Sync (`AutoPersist`):** Restores and backs up all 6 `HKCU` hives every 5 seconds + imports custom `.reg` files from `I:\Apps\OpenGFN\CustomRegistry\`.
  - **Shortcut Sync (`ShortcutSync`):** Persists Desktop `.lnk` & `.url` files as `.lnk.bak` / `.url.bak` with deletion archiving.
  - **Startup Batch (`StartupRunner`) & Jump Into Action (`JumpIntoAction`):** Runs `StartupBatch.bat` and auto-launches any configured Steam AppID (`steam://run/<id>`) or `.exe`/`.lnk`.

## Building & Testing
```bash
# macOS / Linux
./publish.sh

# Windows
publish.bat

# Run all 16 automated unit & integration tests
dotnet test OpenGFN.Tests/OpenGFN.Tests.csproj
```

> **Works Out of the Box:** Even before hosting your own `manifests/*.json`, `OpenGFN.exe` includes built-in embedded fallback manifests for all 14 desktop apps, 3 silent packages, desktop shell, game save paths, and 6 registry hives!
