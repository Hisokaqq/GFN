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
            new AppEntry { Name = "System Informer", FileExtension = "zip", ExeName = "systeminformer.exe", Run = "false", Url = "https://salsanowfiles.work/zips/System.Informer.zip", Version = "1.0.0" },
            new AppEntry { Name = "Explorer++", FileExtension = "zip", ExeName = "Explorer++.exe", Run = "false", Url = "https://download.explorerplusplus.com/stable/1.4.0/explorerpp_x64.zip", Version = "1.4.0" },
            new AppEntry { Name = "7-Zip", FileExtension = "zip", ExeName = "7zFM.exe", Run = "false", Url = "https://salsanowfiles.work/zipsV2/7-Zip.zip", Version = "2026.09.03" },
            new AppEntry { Name = "Notepad++", FileExtension = "zip", ExeName = "notepad++.exe", Run = "false", Url = "https://github.com/notepad-plus-plus/notepad-plus-plus/releases/download/v8.7.5/npp.8.7.5.portable.x64.zip", Version = "8.7.5" },
            new AppEntry { Name = "FDM", FileExtension = "zip", ExeName = "fdm.exe", Run = "false", Url = "https://salsanowfiles.work/zips/FDM.zip", Version = "1.0.0" },
            new AppEntry { Name = "Roblox Cursor Fix", FileExtension = "exe", ExeName = "Roblox Cursor Fix.exe", Run = "false", Url = "https://salsanowfiles.work/exes/CursorFixRobloxWorking6/RobloxCursorFix.exe", Version = "1.0.1" },
            new AppEntry { Name = "GameManager", FileExtension = "exe", ExeName = "GameManager.exe", Run = "false", Url = "https://savegfn.geforcenowspecs.cloud/Game%20Manager.exe", Version = "1.0.0" },
            new AppEntry { Name = "PeaZip File Explorer Archiver", FileExtension = "zip", ExeName = "PeaZip File Explorer Archiver.exe", Run = "false", Url = "https://salsanowfiles.work/zips/PeaZip.zip", Version = "1.0.0" },
            new AppEntry { Name = "CloudStore", FileExtension = "zip", ExeName = "CloudStore.exe", Run = "false", Url = "https://salsanowfiles.work/zips/CloudStore.zip", Version = "1.0.0" },
            new AppEntry { Name = "NVIDIA Profile Inspector", FileExtension = "zip", ExeName = "nvidiaProfileInspector.exe", Run = "false", Url = "https://github.com/Orbmu2k/nvidiaProfileInspector/releases/latest/download/nvidiaProfileInspector.zip", Version = "2.4.0" },
            new AppEntry { Name = "Waterfox", FileExtension = "zip", ExeName = "waterfox.exe", Run = "false", Url = "https://salsanowfiles.work/zips/Waterfox.zip", Version = "1.0.1" },
            new AppEntry { Name = "EZManifest", FileExtension = "zip", ExeName = "EZManifest.exe", Run = "false", Url = "https://salsanowfiles.work/EZManifest/EZManifest-1.2.3.zip", Version = "1.2.3" },
            new AppEntry { Name = "Heroic Launcher", FileExtension = "exe", ExeName = "HeroicLauncherSalsaNOW.exe", Run = "false", Url = "https://salsanowfiles.work/exes/HeroicLauncherSalsaNOW.exe", Version = "1.0.0" },
            new AppEntry { Name = "Steam 64-bit", FileExtension = "exe", ExeName = "SalsaSteamStartup.exe", Run = "false", Url = "https://salsanowfiles.work/exes/SalsaSteamStartup.exe", Version = "1.0.4" },
            new AppEntry { Name = "Antigravity CLI", FileExtension = "exe", ExeName = "agy.exe", Run = "false", Url = "https://storage.googleapis.com/antigravity-public/antigravity-cli/1.5.30-6546581994995712/windows-x64/cli_windows_x64.exe", Version = "1.5.30" }
        };

        public static List<SilentAppEntry> GetDefaultSilentApps() => new List<SilentAppEntry>
        {
            new SilentAppEntry { Name = "Powershell", FileExtension = "exe", FileName = "pwsh", Archive = "true", Run = "false", Url = "https://github.com/PowerShell/PowerShell/releases/download/v7.4.6/PowerShell-7.4.6-win-x64.zip", Version = "7.4.6" },
            new SilentAppEntry { Name = "Open-Shell", FileExtension = "exe", FileName = "StartMenu", Archive = "true", Run = "false", Url = "https://salsanowfiles.work/zips/Open-Shell.zip", Version = "1.0.1" },
            new SilentAppEntry { Name = "SetUserFTA", FileExtension = "exe", FileName = "SetUserFTA", Archive = "false", Run = "false", Url = "https://salsanowfiles.work/exes/SetUserFTA.exe", Version = "1.0.0" }
        };

        public static List<DesktopShellEntry> GetDefaultDesktopShells() => new List<DesktopShellEntry>
        {
            new DesktopShellEntry
            {
                Name = "Zxplorer",
                ExeName = "StartDesktop.exe",
                Run = "true",
                Url = "https://salsanowfiles.work/ExplorerContents/versions/Zxplorer-portable-20261028-2002.zip"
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
