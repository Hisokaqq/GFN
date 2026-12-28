using System;
using System.Collections.Generic;

namespace OpenGFN.Installers
{
    internal static class DefaultManifests
    {
        public static bool IsUnconfiguredPlaceholderUrl(string url)
        {
            return string.IsNullOrWhiteSpace(url) ||
                   url.IndexOf("your-org/OpenGFN", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static List<AppEntry> GetDefaultDesktopApps() => new List<AppEntry>
        {
            new AppEntry { Name = "System Informer", FileExtension = "zip", ExeName = "SystemInformer.exe", Run = "false", Url = "https://github.com/winsiderss/si-builds/releases/download/4.0.26345.1956/systeminformer-build-win64-bin.zip", Version = "4.0.26345.1956" },
            new AppEntry { Name = "Explorer++", FileExtension = "zip", ExeName = "Explorer++.exe", Run = "false", Url = "https://download.explorerplusplus.com/stable/1.4.0/explorerpp_x64.zip", Version = "1.4.0" },
            new AppEntry { Name = "7-Zip", FileExtension = "zip", ExeName = "7zFM.exe", Run = "false", Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/7-Zip.zip", Version = "2026.09.03" },
            new AppEntry { Name = "Notepad++", FileExtension = "zip", ExeName = "notepad++.exe", Run = "false", Url = "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.7.5/npp.8.7.5.portable.x64.zip", Version = "8.7.5" },
            new AppEntry { Name = "FDM", FileExtension = "zip", ExeName = "fdm.exe", Run = "false", Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/FDM.zip", Version = "1.0.0" },
            new AppEntry { Name = "Roblox Cursor Fix", FileExtension = "exe", ExeName = "Roblox Cursor Fix.exe", Run = "false", Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/Roblox.Cursor.Fix.exe", Version = "1.0.1" },
            new AppEntry { Name = "GameManager", FileExtension = "exe", ExeName = "GameManager.exe", Run = "false", Url = "https://savegfn.geforcenowspecs.cloud/Game%20Manager.exe", Version = "1.0.0" },
            new AppEntry { Name = "PeaZip File Explorer Archiver", FileExtension = "zip", ExeName = "peazip.exe", Run = "false", Url = "https://github.com/peazip/PeaZip/releases/download/11.5.0/peazip_portable-11.5.0.WIN64.zip", Version = "11.5.0" },
            new AppEntry { Name = "NVIDIA Profile Inspector", FileExtension = "zip", ExeName = "nvidiaProfileInspector.exe", Run = "false", Url = "https://github.com/Orbmu2k/nvidiaProfileInspector/releases/latest/download/nvidiaProfileInspector.zip", Version = "2.4.0" },
            new AppEntry { Name = "Waterfox", FileExtension = "zip", ExeName = "waterfox.exe", Run = "false", Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/Waterfox.zip", Version = "1.0.2" },
            new AppEntry { Name = "Heroic Launcher", FileExtension = "exe", ExeName = "Heroic-Portable-x64.exe", Run = "false", Url = "https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/releases/download/v2.22.4/Heroic-2.22.4-Portable-x64.exe", Version = "2.22.4" },
            new AppEntry { Name = "Antigravity CLI", FileExtension = "exe", ExeName = "agy.exe", Run = "false", Url = "https://storage.googleapis.com/antigravity-public/antigravity-cli/1.5.30-6546581994995712/windows-x64/cli_windows_x64.exe", Version = "1.5.30" },
            new AppEntry { Name = "qBittorrent", FileExtension = "zip", ExeName = "qbittorrent.exe", Run = "false", Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/qBittorrent.zip", Version = "1.0.0" },
            new AppEntry { Name = "WinRust", FileExtension = "winrust", ExeName = "rust-explorer.exe", Run = "false", Url = "https://github.com/Lemxy/WinRust/releases/download/v0.8.5/WinRust.exe", Version = "0.8.5" },
            new AppEntry { Name = "SalsaSteam", FileExtension = "exe", ExeName = "SteamSetup.exe", Run = "false", Url = "https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe", Version = "1.0.0" }
        };

        public static List<SilentAppEntry> GetDefaultSilentApps() => new List<SilentAppEntry>
        {
            new SilentAppEntry { Name = "Powershell", FileExtension = "exe", FileName = "pwsh", Archive = "true", Run = "false", Url = "https://github.com/PowerShell/PowerShell/releases/download/v7.4.6/PowerShell-7.4.6-win-x64.zip", Version = "7.4.6" },
            new SilentAppEntry { Name = "Aria2", FileExtension = "exe", FileName = "aria2c", Archive = "true", Run = "false", Url = "https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip", Version = "1.37.0" }
        };

        public static List<DesktopShellEntry> GetDefaultDesktopShells() => new List<DesktopShellEntry>
        {
            new DesktopShellEntry
            {
                Name = "WinXShell",
                ExeName = "WinXShell.exe",
                Run = "true",
                Url = "https://github.com/dpadGuy/SalsaNOWThings/releases/download/Things/WinXShell_x64.zip"
            }
        };

        public static List<string> GetDefaultGameSavePaths() => new List<string>
        {
            @"C:\Users\Public\Documents",
            @"C:\Program Files (x86)\Steam\steam\games"
        };

        public static List<RegistryEntry> GetDefaultRegistryEntries() => new List<RegistryEntry>
        {
            new RegistryEntry { Key = @"HKCU\Software", File = "Software.reg" },
            new RegistryEntry { Key = @"HKCU\Software\Microsoft\Windows\Shell\Bags\1\Desktop", File = "Desktop.reg" },
            new RegistryEntry { Key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", File = "Advancedexplorer.reg" },
            new RegistryEntry { Key = @"HKEY_CURRENT_USER\Software\Classes\CLSID", File = "CLSID.reg" },
            new RegistryEntry { Key = @"HKCU\Software\Explorer++", File = "Explorerplusplus.reg" },
            new RegistryEntry { Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband", File = "Taskband.reg" }
        };
    }
}
