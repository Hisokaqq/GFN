# GFN Unchained

![GFN Unchained Banner](assets/wallpaper.jpg)

**GFN Unchained** is an original, custom-engineered **.NET Framework 4.8 (x64)** cloud desktop environment, telemetry hub, and persistence engine built for **NVIDIA GeForce NOW Install-to-Play** sessions.

Created by **Hisokaqq** (`https://github.com/Hisokaqq/GFN`).

---

## Signature Highlights
- **GFN Unchained Control Hub (`--hub` / `--settings`):**
  A dedicated dark obsidian-and-emerald sidebar dashboard with **live `I:\` persistent storage & CPU telemetry**, one-click quick actions (launch PowerShell 7 `pwsh`, open workspace, inspect logs, purge `DXCache`), **Wallpaper Studio**, **Startup Script Runner**, and a built-in **Custom Portable App Installer** (`custom-apps.json`).
- **Custom Signature Identity:**
  Ships with an embedded multi-resolution **GFN Unchained** vector badge icon (`GFNUnchained.ico`), custom 1080p dark obsidian wallpaper (`assets/wallpaper.jpg` + procedural GDI+ renderer), and **Stealth Boot** (automatically hides the console window once initialization finishes).
- **14 Preconfigured Desktop Apps (`manifests/apps.json`):**
  `System Informer`, `Explorer++`, `7-Zip`, `Notepad++`, `FDM`, `Roblox Cursor Fix`, `GameManager`, `PeaZip File Explorer Archiver`, `CloudStore`, `NVIDIA Profile Inspector`, `Waterfox`, `EZManifest`, `Heroic Launcher`, and `Steam 64-bit`.
- **Silent Background Tools & Shell Engine:**
  - **PowerShell 7 (`pwsh`)** + automatic **.NET 6.0–10.0** shared runtimes registered in `HKCU\Environment`.
  - **Open-Shell** + **Zxplorer (`StartDesktop.exe`)** shell engine with classic context menus, dark mode, and a 5-second shell watchdog.
  - **SetUserFTA** user-space file associations.
- **In-Process Session Hotkey Engine:**
  - `Ctrl + F4` → Close active window
  - `Ctrl + L` → Show / Toggle Desktop
  - `Ctrl + Tab` → Switch top-level window
  - `Ctrl + Win` → Open Start Menu
- **NVAPI GPU Boost & Persistence Engine:**
  - Forces global **Prefer Maximum Performance** GPU profile via `nvapi64.dll`.
  - Syncs Desktop `.lnk.bak` / `.url.bak` shortcuts, backs up 6 `HKCU` registry hives every 5 seconds, links NTFS directory junctions for game saves on `I:\Apps\GFNUnchained\Game Saves`, and guards against EAC / Steam `LaunchOptions` session issues.

---

## Quick Download Links
- **Updater Bootstrapper:** `https://github.com/Hisokaqq/GFN/releases/latest/download/GFNUnchainedUpdater.exe`
- **Standalone Executable:** `https://github.com/Hisokaqq/GFN/releases/latest/download/GFNUnchained.exe`

## Building & Testing Locally
```bash
./publish.sh
dotnet test OpenGFN.Tests/OpenGFN.Tests.csproj
```
