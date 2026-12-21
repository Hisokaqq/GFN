using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Installers
{
    internal enum DefaultBrowserResult
    {
        WaterfoxNotInstalled,
        AppliedSilently,
        RegisteredNeedsWindowsSettings
    }

    internal static class SilentAppInstaller
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        public const string WaterfoxProgId = "GFNUnchained.Waterfox";

        public static async Task InstallAndConfigureAsync(string baseDirectory, string manifestUrl)
        {
            string silentDir = Path.Combine(baseDirectory, "SilentApps");
            Directory.CreateDirectory(silentDir);

            ConfigureEnvironmentPaths(baseDirectory);

            List<SilentAppEntry> apps = await LoadManifestAsync(manifestUrl);
            CleanupObsoleteEntries(silentDir, apps);

            await Task.WhenAll(apps.Select(app => InstallSingleSilentAsync(app, silentDir)));

            ConfigureAria2(baseDirectory);

            Logger.Success("Silent background tools configured.");
        }

        public static void ConfigureEnvironmentPaths(string baseDirectory)
        {
            string dotnetRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "dotnet");
            string powershellRoot = Path.Combine(baseDirectory, "SilentApps", "Powershell");
            string aria2Root = Path.Combine(baseDirectory, "SilentApps", "Aria2");
            string portableAppsRoot = Path.Combine(baseDirectory, "PortableApps");
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);
            Environment.SetEnvironmentVariable("POWERSHELL_ROOT", powershellRoot);
            Environment.SetEnvironmentVariable("ARIA2_ROOT", aria2Root);
            if (!string.IsNullOrWhiteSpace(userProfile) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HOME")))
                Environment.SetEnvironmentVariable("HOME", userProfile);

            // Never leave a Windows path in BROWSER (breaks CLI browser launchers that split BROWSER on ':').
            bool changed = RemoveBrokenBrowserEnvVar(broadcast: false);

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            currentPath = AddPathIfMissing(currentPath, dotnetRoot);
            currentPath = AddPathIfMissing(currentPath, powershellRoot);
            currentPath = AddPathIfMissing(currentPath, aria2Root);
            currentPath = AddPathIfMissing(currentPath, portableAppsRoot);
            Environment.SetEnvironmentVariable("PATH", currentPath);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey envKey = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (envKey != null)
                    {
                        bool registryChanged = false;
                        registryChanged |= SetRegistryStringIfChanged(envKey, "DOTNET_ROOT", dotnetRoot, RegistryValueKind.String);
                        registryChanged |= SetRegistryStringIfChanged(envKey, "POWERSHELL_ROOT", powershellRoot, RegistryValueKind.String);
                        registryChanged |= SetRegistryStringIfChanged(envKey, "ARIA2_ROOT", aria2Root, RegistryValueKind.String);
                        if (!string.IsNullOrWhiteSpace(userProfile) && envKey.GetValue("HOME") == null)
                        {
                            envKey.SetValue("HOME", userProfile, RegistryValueKind.String);
                            registryChanged = true;
                        }

                        string existingUserPath = envKey.GetValue("Path", string.Empty, RegistryValueOptions.DoNotExpandEnvironmentNames)?.ToString() ?? string.Empty;
                        string updatedUserPath = existingUserPath;
                        updatedUserPath = AddPathIfMissing(updatedUserPath, dotnetRoot);
                        updatedUserPath = AddPathIfMissing(updatedUserPath, powershellRoot);
                        updatedUserPath = AddPathIfMissing(updatedUserPath, aria2Root);
                        updatedUserPath = AddPathIfMissing(updatedUserPath, portableAppsRoot);

                        if (!string.Equals(existingUserPath, updatedUserPath, StringComparison.Ordinal))
                        {
                            envKey.SetValue("Path", updatedUserPath, RegistryValueKind.ExpandString);
                            registryChanged = true;
                        }

                        if (registryChanged)
                        {
                            envKey.Flush();
                            changed = true;
                        }
                    }
                }

                if (changed)
                    NativeMethods.BroadcastEnvironmentChange();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not persist HKCU\\Environment PATH: {ex.Message}");
            }
        }

        private static bool SetRegistryStringIfChanged(RegistryKey key, string name, string value, RegistryValueKind kind)
        {
            string existing = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.Equals(existing, value, StringComparison.Ordinal))
                return false;

            key.SetValue(name, value, kind);
            return true;
        }

        public static string AddPathIfMissing(string currentPath, string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return currentPath ?? string.Empty;

            if (string.IsNullOrWhiteSpace(currentPath))
                return directory;

            string normalizedTarget = directory.TrimEnd('\\', '/');
            bool exists = currentPath
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(p => string.Equals(p.TrimEnd('\\', '/'), normalizedTarget, StringComparison.OrdinalIgnoreCase));

            return exists ? currentPath : currentPath.TrimEnd(';') + ";" + directory;
        }

        private static async Task InstallSingleSilentAsync(SilentAppEntry app, string silentDir)
        {
            if (app == null || string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Url))
                return;

            var sw = Stopwatch.StartNew();
            long downloadedBytes = 0;
            string note = "cached";

            try
            {
                string versionKey = string.IsNullOrWhiteSpace(app.Version) ? "1.0.0" : app.Version.Trim();
                bool isArchive = string.Equals(app.Archive, "true", StringComparison.OrdinalIgnoreCase) ||
                                 app.Url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                bool shouldRun = string.Equals(app.Run, "true", StringComparison.OrdinalIgnoreCase);

                if (isArchive)
                {
                    string appDir = Path.Combine(silentDir, app.Name);
                    string marker = Path.Combine(appDir, ".version");

                    if (!Directory.Exists(appDir) || !File.Exists(marker) ||
                        !string.Equals(File.ReadAllText(marker).Trim(), versionKey, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info($"Installing silent package: {app.Name} ({versionKey})...");
                        if (Directory.Exists(appDir))
                            Directory.Delete(appDir, recursive: true);

                        string zipPath = appDir + ".zip";
                        downloadedBytes = await DownloadFileAsync(app.Url, zipPath);
                        note = "downloaded+extracted";
                        ZipFile.ExtractToDirectory(zipPath, appDir);
                        File.Delete(zipPath);
                        string expectedBinary = !string.IsNullOrWhiteSpace(app.FileName) && !string.IsNullOrWhiteSpace(app.FileExtension)
                            ? $"{app.FileName}.{app.FileExtension}"
                            : null;
                        FlattenNestedToolDirectory(appDir, expectedBinary);
                        File.WriteAllText(marker, versionKey);
                        Logger.Info($"Installed silent package {app.Name} in {BootProfiler.FormatDuration(sw.Elapsed)} ({BootProfiler.FormatSizeWithGb(downloadedBytes)}).");
                    }

                    string exePath = Path.Combine(appDir, $"{app.FileName}.{app.FileExtension}");
                    if (!File.Exists(exePath))
                        FlattenNestedToolDirectory(appDir, $"{app.FileName}.{app.FileExtension}");
                    if (shouldRun && File.Exists(exePath) && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = exePath, WorkingDirectory = appDir });
                    }
                }
                else
                {
                    string filePath = Path.Combine(silentDir, $"{app.FileName}.{app.FileExtension}");
                    string marker = filePath + ".version";

                    if (!File.Exists(filePath) || !File.Exists(marker) ||
                        !string.Equals(File.ReadAllText(marker).Trim(), versionKey, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info($"Downloading silent tool: {app.Name} ({versionKey})...");
                        downloadedBytes = await DownloadFileAsync(app.Url, filePath);
                        note = "downloaded";
                        File.WriteAllText(marker, versionKey);
                        Logger.Info($"Downloaded silent tool {app.Name} in {BootProfiler.FormatDuration(sw.Elapsed)} ({BootProfiler.FormatSizeWithGb(downloadedBytes)}).");
                    }

                    if (shouldRun && File.Exists(filePath) && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = filePath, WorkingDirectory = silentDir });
                    }
                }
            }
            catch (Exception ex)
            {
                note = "failed";
                Logger.Warn($"Silent tool '{app.Name}' install failed: {ex.Message}");
            }
            finally
            {
                sw.Stop();
                BootProfiler.RecordItem($"Silent: {app.Name}", sw.Elapsed, downloadedBytes, note);
            }
        }

        public static void FlattenNestedToolDirectory(string appDir, string expectedFileName)
        {
            if (string.IsNullOrWhiteSpace(appDir) || string.IsNullOrWhiteSpace(expectedFileName) || !Directory.Exists(appDir))
                return;

            string rootTarget = Path.Combine(appDir, expectedFileName);
            if (File.Exists(rootTarget))
                return;

            string nested = Directory.GetFiles(appDir, expectedFileName, SearchOption.AllDirectories).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(nested))
                return;

            string sourceDir = Path.GetDirectoryName(nested);
            if (string.IsNullOrWhiteSpace(sourceDir) ||
                string.Equals(Path.GetFullPath(sourceDir).TrimEnd('\\', '/'), Path.GetFullPath(appDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return;

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string dest = Path.Combine(appDir, Path.GetFileName(file));
                if (File.Exists(dest))
                    File.Delete(dest);
                File.Move(file, dest);
            }

            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                string dest = Path.Combine(appDir, Path.GetFileName(dir));
                if (!Directory.Exists(dest))
                    Directory.Move(dir, dest);
            }

            string cleanup = sourceDir;
            string normalizedRoot = Path.GetFullPath(appDir).TrimEnd('\\', '/');
            while (!string.IsNullOrWhiteSpace(cleanup) &&
                   !string.Equals(Path.GetFullPath(cleanup).TrimEnd('\\', '/'), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(cleanup) || Directory.EnumerateFileSystemEntries(cleanup).Any())
                    break;
                try { Directory.Delete(cleanup, false); } catch { break; }
                cleanup = Path.GetDirectoryName(cleanup);
            }
        }

        public static void ConfigureAria2(string baseDirectory, string userHomeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return;

            try
            {
                string aria2Dir = Path.Combine(baseDirectory, "SilentApps", "Aria2");
                if (Directory.Exists(aria2Dir))
                {
                    FlattenNestedToolDirectory(aria2Dir, "aria2c.exe");

                    string aria2Exe = Path.Combine(aria2Dir, "aria2c.exe");
                    if (File.Exists(aria2Exe))
                    {
                        // Create an `aria2.cmd` shim alongside `aria2c.exe` so both `aria2` and `aria2c`
                        // work seamlessly from cmd.exe and PowerShell (pwsh).
                        string shimPath = Path.Combine(aria2Dir, "aria2.cmd");
                        const string shimContent = "@echo off\r\n\"%~dp0aria2c.exe\" %*\r\n";
                        if (!File.Exists(shimPath) || !string.Equals(File.ReadAllText(shimPath), shimContent, StringComparison.Ordinal))
                            File.WriteAllText(shimPath, shimContent, Encoding.ASCII);
                    }
                }

                // Persist user-editable aria2.conf in baseDirectory (I:\Apps\GFNUnchained\aria2.conf)
                // and sync it to %USERPROFILE%\.aria2\aria2.conf on every boot so aria2c loads it automatically.
                string persistentConf = Path.Combine(baseDirectory, "aria2.conf");
                if (!File.Exists(persistentConf))
                {
                    Directory.CreateDirectory(baseDirectory);
                    File.WriteAllText(persistentConf, DefaultAria2Config, new UTF8Encoding(false));
                }

                string userHome = !string.IsNullOrWhiteSpace(userHomeOverride)
                    ? userHomeOverride
                    : (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                        ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                        : null);
                if (!string.IsNullOrWhiteSpace(userHome))
                {
                    string userAria2Dir = Path.Combine(userHome, ".aria2");
                    Directory.CreateDirectory(userAria2Dir);
                    string userConf = Path.Combine(userAria2Dir, "aria2.conf");
                    File.Copy(persistentConf, userConf, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not configure aria2 defaults: {ex.Message}");
            }
        }

        private const string DefaultAria2Config =
            "# GFN Unchained default aria2 configuration\n" +
            "# Persisted in I:\\Apps\\GFNUnchained\\aria2.conf and synced to %USERPROFILE%\\.aria2\\aria2.conf on boot.\n" +
            "continue=true\n" +
            "max-concurrent-downloads=5\n" +
            "max-connection-per-server=16\n" +
            "split=16\n" +
            "min-split-size=1M\n" +
            "file-allocation=none\n" +
            "auto-file-renaming=true\n" +
            "allow-overwrite=false\n" +
            "enable-dht=true\n" +
            "bt-enable-lpd=false\n" +
            "follow-torrent=true\n" +
            "seed-time=0\n" +
            "console-log-level=notice\n" +
            "summary-interval=5\n" +
            "enable-color=true\n" +
            "human-readable=true\n";

        private static void CleanupObsoleteEntries(string silentDir, List<SilentAppEntry> apps)
        {
            var allowedDirs = new HashSet<string>(
                apps.Where(a => string.Equals(a.Archive, "true", StringComparison.OrdinalIgnoreCase) ||
                                (a.Url != null && a.Url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                    .Select(a => a.Name),
                StringComparer.OrdinalIgnoreCase);

            var allowedFiles = new HashSet<string>(
                apps.Where(a => !string.Equals(a.Archive, "true", StringComparison.OrdinalIgnoreCase))
                    .Select(a => $"{a.FileName}.{a.FileExtension}"),
                StringComparer.OrdinalIgnoreCase);

            foreach (string dir in Directory.GetDirectories(silentDir))
            {
                if (!allowedDirs.Contains(Path.GetFileName(dir)))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }

            foreach (string file in Directory.GetFiles(silentDir))
            {
                string name = Path.GetFileName(file);
                if (name.EndsWith(".version", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!allowedFiles.Contains(name))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }

        /// <summary>
        /// Returns true when Open-Shell's persisted Start Menu settings still expose Windows'
        /// broken default shutdown button, lack our --shutdown session command, or contain legacy
        /// SalsaNOW menu entries.
        /// </summary>
        public static bool ShouldApplyOpenShellConfig(string shutdownCommand, string[] menuItems)
        {
            if (!string.Equals(shutdownCommand, "CommandNone", StringComparison.OrdinalIgnoreCase))
                return true;

            if (menuItems == null || menuItems.Length == 0)
                return true;

            bool hasShutdownCommand = false;
            foreach (string line in menuItems)
            {
                if (string.IsNullOrEmpty(line))
                    continue;

                if (line.IndexOf("SalsaNOW", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                if (line.IndexOf("--shutdown", StringComparison.OrdinalIgnoreCase) >= 0)
                    hasShutdownCommand = true;
            }

            return !hasShutdownCommand;
        }

        /// <summary>
        /// Builds a GFN Unchained Open-Shell Start Menu XML configuration that hides the broken
        /// Windows shutdown button (which requires SeShutdownPrivilege) and provides a working
        /// Shutdown Session item plus GFN Unchained Hub, Explorer++, and PowerShell 7 shortcuts.
        /// </summary>
        public static string BuildOpenShellMenuSettingsXml(
            string baseDirectory,
            string openShellDir,
            string launcherExePath)
        {
            string exe = !string.IsNullOrWhiteSpace(launcherExePath)
                ? launcherExePath
                : Path.Combine(baseDirectory, "GFNUnchained.exe");

            string settingsIcon = Path.Combine(openShellDir, "icons", "settings.ico");
            string shutdownIcon = Path.Combine(openShellDir, "icons", "shutdown.ico");
            string explorerPpExe = Path.Combine(baseDirectory, "PortableApps", "Explorer++", "Explorer++.exe");
            string pwshExe = Path.Combine(baseDirectory, "SilentApps", "Powershell", "pwsh.exe");

            string hubIconValue = File.Exists(settingsIcon) ? settingsIcon : $"{exe}, 0";
            string shutdownIconValue = File.Exists(shutdownIcon) ? shutdownIcon : "shell32.dll, 27";
            string explorerIconValue = File.Exists(explorerPpExe) ? $"{explorerPpExe}, 0" : "shell32.dll, 4";
            string pwshIconValue = File.Exists(pwshExe) ? $"{pwshExe}, 0" : "shell32.dll, 24";

            string Esc(string value) =>
                (value ?? string.Empty)
                    .Replace("&", "&amp;")
                    .Replace("<", "&lt;")
                    .Replace(">", "&gt;");

            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\"?>");
            sb.AppendLine("<Settings component=\"StartMenu\" version=\"4.4.196\">");
            sb.AppendLine("\t<MenuStyle value=\"Win7\"/>");
            sb.AppendLine("\t<ProgramsStyle value=\"Inline\"/>");
            sb.AppendLine("\t<PinnedPrograms value=\"PinnedItems\"/>");
            sb.AppendLine("\t<RecentPrograms value=\"None\"/>");
            sb.AppendLine("\t<RecentMetroApps value=\"0\"/>");
            sb.AppendLine("\t<MaxRecentPrograms value=\"10\"/>");
            sb.AppendLine("\t<RecentProgsTop value=\"0\"/>");
            sb.AppendLine("\t<RecentSortName value=\"0\"/>");
            sb.AppendLine("\t<RecentProgKeys value=\"NoKey\"/>");
            sb.AppendLine("\t<EnableJumplists value=\"1\"/>");
            sb.AppendLine("\t<ShutdownCommand value=\"CommandNone\"/>");
            sb.AppendLine("\t<MainMenuAnimation value=\"Slide\"/>");
            sb.AppendLine("\t<SkinW7 value=\"Fluent-Refresh_1.6b.2\"/>");
            sb.AppendLine("\t<SkinVariationW7 value=\"\"/>");
            sb.AppendLine("\t<SkinOptionsW7>");
            sb.AppendLine("\t\t<Line>DARK_MAIN=0</Line>");
            sb.AppendLine("\t\t<Line>METRO_MAIN=0</Line>");
            sb.AppendLine("\t\t<Line>LIGHT_MAIN=0</Line>");
            sb.AppendLine("\t\t<Line>AUTOMODE_MAIN=1</Line>");
            sb.AppendLine("\t\t<Line>DARK_SUBMENU=0</Line>");
            sb.AppendLine("\t\t<Line>METRO_SUBMENU=0</Line>");
            sb.AppendLine("\t\t<Line>LIGHT_SUBMENU=0</Line>");
            sb.AppendLine("\t\t<Line>AUTOMODE_SUBMENU=1</Line>");
            sb.AppendLine("\t\t<Line>SUBMENU_SEPARATORS=1</Line>");
            sb.AppendLine("\t\t<Line>DARK_SEARCH=0</Line>");
            sb.AppendLine("\t\t<Line>METRO_SEARCH=0</Line>");
            sb.AppendLine("\t\t<Line>LIGHT_SEARCH=0</Line>");
            sb.AppendLine("\t\t<Line>AUTOMODE_SEARCH=1</Line>");
            sb.AppendLine("\t\t<Line>SEARCH_FRAME=1</Line>");
            sb.AppendLine("\t\t<Line>SEARCH_COLOR=0</Line>");
            sb.AppendLine("\t\t<Line>MODERN_SEARCH=1</Line>");
            sb.AppendLine("\t\t<Line>SEARCH_ITALICS=0</Line>");
            sb.AppendLine("\t\t<Line>NONE=0</Line>");
            sb.AppendLine("\t\t<Line>SEPARATOR=0</Line>");
            sb.AppendLine("\t\t<Line>TWO_TONE=1</Line>");
            sb.AppendLine("\t\t<Line>CLASSIC_SELECTOR=1</Line>");
            sb.AppendLine("\t\t<Line>HALF_SELECTOR=0</Line>");
            sb.AppendLine("\t\t<Line>CURVED_MENUSEL=1</Line>");
            sb.AppendLine("\t\t<Line>CURVED_SUBMENU=1</Line>");
            sb.AppendLine("\t\t<Line>TRANSPARENT=0</Line>");
            sb.AppendLine("\t\t<Line>OPAQUE_SUBMENU=1</Line>");
            sb.AppendLine("\t\t<Line>OPAQUE_MENU=0</Line>");
            sb.AppendLine("\t\t<Line>OPAQUE=0</Line>");
            sb.AppendLine("\t\t<Line>STANDARD=1</Line>");
            sb.AppendLine("\t\t<Line>SMALL_MAIN2=0</Line>");
            sb.AppendLine("\t\t<Line>SMALL_ICONS=0</Line>");
            sb.AppendLine("\t\t<Line>COMPACT_SUBMENU=0</Line>");
            sb.AppendLine("\t\t<Line>PRESERVE_MAIN2=0</Line>");
            sb.AppendLine("\t\t<Line>LESS_PADDING=0</Line>");
            sb.AppendLine("\t\t<Line>EXTRA_PADDING=1</Line>");
            sb.AppendLine("\t\t<Line>24_PADDING=0</Line>");
            sb.AppendLine("\t\t<Line>LARGE_PROGRAMS=0</Line>");
            sb.AppendLine("\t\t<Line>TRANSPARENT_SHUTDOWN=0</Line>");
            sb.AppendLine("\t\t<Line>OUTLINE_SHUTDOWN=0</Line>");
            sb.AppendLine("\t\t<Line>BUTTON_SHUTDOWN=1</Line>");
            sb.AppendLine("\t\t<Line>EXPERIMENTAL_SHUTDOWN=0</Line>");
            sb.AppendLine("\t\t<Line>LARGE_FONT=0</Line>");
            sb.AppendLine("\t\t<Line>CONNECTED_BORDER=0</Line>");
            sb.AppendLine("\t\t<Line>FLOATING_BORDER=1</Line>");
            sb.AppendLine("\t\t<Line>LARGE_SUBMENU=1</Line>");
            sb.AppendLine("\t\t<Line>LARGE_LISTS=0</Line>");
            sb.AppendLine("\t\t<Line>THIN_MAIN2=0</Line>");
            sb.AppendLine("\t\t<Line>EXPERIMENTAL_MAIN2=0</Line>");
            sb.AppendLine("\t\t<Line>USER_IMAGE=1</Line>");
            sb.AppendLine("\t\t<Line>USER_OUTSIDE=0</Line>");
            sb.AppendLine("\t\t<Line>SCALING_USER=1</Line>");
            sb.AppendLine("\t\t<Line>56=0</Line>");
            sb.AppendLine("\t\t<Line>64=0</Line>");
            sb.AppendLine("\t\t<Line>TRANSPARENT_USER=0</Line>");
            sb.AppendLine("\t\t<Line>UWP_SCROLLBAR=0</Line>");
            sb.AppendLine("\t\t<Line>MODERN_SCROLLBAR=1</Line>");
            sb.AppendLine("\t\t<Line>SMALL_ARROWS=1</Line>");
            sb.AppendLine("\t\t<Line>ICON_FRAME=0</Line>");
            sb.AppendLine("\t\t<Line>SEARCH_SEPARATOR=0</Line>");
            sb.AppendLine("\t\t<Line>NO_PROGRAMS_BUTTON=0</Line>");
            sb.AppendLine("\t</SkinOptionsW7>");
            sb.AppendLine("\t<EnableStartButton value=\"0\"/>");
            sb.AppendLine("\t<SkipMetro value=\"1\"/>");
            sb.AppendLine("\t<MenuItems7>");
            sb.AppendLine("\t\t<Line>Item1.Command=user_files</Line>");
            sb.AppendLine("\t\t<Line>Item1.Settings=NOEXPAND</Line>");
            sb.AppendLine("\t\t<Line>Item2.Command=user_documents</Line>");
            sb.AppendLine("\t\t<Line>Item2.Settings=NOEXPAND</Line>");
            sb.AppendLine("\t\t<Line>Item3.Command=user_pictures</Line>");
            sb.AppendLine("\t\t<Line>Item3.Settings=NOEXPAND</Line>");
            sb.AppendLine("\t\t<Line>Item4.Command=user_music</Line>");
            sb.AppendLine("\t\t<Line>Item4.Settings=NOEXPAND</Line>");
            sb.AppendLine("\t\t<Line>Item5.Command=user_videos</Line>");
            sb.AppendLine("\t\t<Line>Item5.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item6.Command=downloads</Line>");
            sb.AppendLine("\t\t<Line>Item6.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item7.Command=homegroup</Line>");
            sb.AppendLine("\t\t<Line>Item7.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item8.Command=separator</Line>");
            sb.AppendLine("\t\t<Line>Item9.Command=games</Line>");
            sb.AppendLine("\t\t<Line>Item9.Settings=TRACK_RECENT|NOEXPAND|ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item10.Command=favorites</Line>");
            sb.AppendLine("\t\t<Line>Item10.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item11.Command=computer</Line>");
            sb.AppendLine("\t\t<Line>Item11.Settings=NOEXPAND</Line>");
            sb.AppendLine("\t\t<Line>Item12.Command=network</Line>");
            sb.AppendLine("\t\t<Line>Item12.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item13.Command=network_connections</Line>");
            sb.AppendLine("\t\t<Line>Item13.Settings=ITEM_DISABLED</Line>");
            sb.AppendLine("\t\t<Line>Item14.Command=run</Line>");
            sb.AppendLine("\t\t<Line>Item15.Command=separator</Line>");
            sb.AppendLine($"\t\t<Line>Item16.Command=\"{Esc(exe)}\" --settings</Line>");
            sb.AppendLine("\t\t<Line>Item16.Label=GFN Unchained Hub</Line>");
            sb.AppendLine($"\t\t<Line>Item16.Icon={Esc(hubIconValue)}</Line>");
            sb.AppendLine($"\t\t<Line>Item17.Command=\"{Esc(explorerPpExe)}\"</Line>");
            sb.AppendLine("\t\t<Line>Item17.Label=Explorer++ (Files)</Line>");
            sb.AppendLine($"\t\t<Line>Item17.Icon={Esc(explorerIconValue)}</Line>");
            sb.AppendLine($"\t\t<Line>Item18.Command=\"{Esc(pwshExe)}\"</Line>");
            sb.AppendLine("\t\t<Line>Item18.Label=PowerShell 7</Line>");
            sb.AppendLine($"\t\t<Line>Item18.Icon={Esc(pwshIconValue)}</Line>");
            sb.AppendLine("\t\t<Line>Item19.Command=separator</Line>");
            sb.AppendLine("\t\t<Line>Item20.Command=cmd /c</Line>");
            sb.AppendLine("\t\t<Line>Item20.Label=\u2800</Line>");
            sb.AppendLine("\t\t<Line>Item20.Icon=shell32.dll, 50</Line>");
            sb.AppendLine("\t\t<Line>Item21.Command=cmd /c</Line>");
            sb.AppendLine("\t\t<Line>Item21.Label=\u2800</Line>");
            sb.AppendLine("\t\t<Line>Item21.Icon=shell32.dll, 50</Line>");
            sb.AppendLine("\t\t<Line>Item22.Command=cmd /c</Line>");
            sb.AppendLine("\t\t<Line>Item22.Label=\u2800</Line>");
            sb.AppendLine("\t\t<Line>Item22.Icon=shell32.dll, 50</Line>");
            sb.AppendLine($"\t\t<Line>Item23.Command=\"{Esc(exe)}\" --shutdown</Line>");
            sb.AppendLine("\t\t<Line>Item23.Label=Shutdown Session</Line>");
            sb.AppendLine("\t\t<Line>Item23.Tip=Flush saves &amp; registry and end the GeForce NOW session cleanly</Line>");
            sb.AppendLine($"\t\t<Line>Item23.Icon={Esc(shutdownIconValue)}</Line>");
            sb.AppendLine("\t</MenuItems7>");
            sb.AppendLine("</Settings>");
            return sb.ToString();
        }

        public static void ConfigureAndStartOpenShell(string baseDirectory, string launcherExePath)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string openShellDir = Path.Combine(baseDirectory, "SilentApps", "Open-Shell");
            string openShellExe = Path.Combine(openShellDir, "StartMenu.exe");
            if (!File.Exists(openShellExe))
                return;

            try
            {
                string legacySalsaIcon = Path.Combine(openShellDir, "icons", "salsanow.ico");
                if (File.Exists(legacySalsaIcon))
                {
                    try { File.Delete(legacySalsaIcon); } catch { }
                }

                string xmlPath = Path.Combine(openShellDir, "Menu Settings.xml");
                string xmlContent = BuildOpenShellMenuSettingsXml(baseDirectory, openShellDir, launcherExePath);
                File.WriteAllText(xmlPath, xmlContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                string currentShutdownCmd = null;
                string[] currentMenuItems = null;
                try
                {
                    using (RegistryKey settingsKey = Registry.CurrentUser.OpenSubKey(@"Software\OpenShell\StartMenu\Settings"))
                    {
                        currentShutdownCmd = settingsKey?.GetValue("ShutdownCommand") as string;
                        currentMenuItems = settingsKey?.GetValue("MenuItems7") as string[];
                    }
                }
                catch { }

                bool appliedXml = false;
                if (ShouldApplyOpenShellConfig(currentShutdownCmd, currentMenuItems))
                {
                    try
                    {
                        using (RegistryKey rootKey = Registry.CurrentUser.CreateSubKey(@"Software\OpenShell\StartMenu"))
                        {
                            rootKey?.SetValue("ShowedStyle2", 1, RegistryValueKind.DWord);
                        }
                    }
                    catch { }

                    using (Process importProc = SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = openShellExe,
                        Arguments = $"-xml \"{xmlPath}\"",
                        WorkingDirectory = openShellDir
                    }))
                    {
                        importProc?.WaitForExit(5000);
                    }

                    appliedXml = true;
                    Logger.Success("Applied GFN Unchained Start Menu layout (with working Shutdown Session).");
                }

                Process[] running = Process.GetProcessesByName("StartMenu");
                bool alreadyRunning = running.Length > 0;
                foreach (Process p in running) p.Dispose();

                if (!alreadyRunning)
                {
                    SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = openShellExe,
                        WorkingDirectory = openShellDir
                    });
                    Logger.Info("Started Open-Shell Start Menu.");
                }
                else if (appliedXml)
                {
                    using (Process reloadProc = SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = openShellExe,
                        Arguments = "-reloadsettings",
                        WorkingDirectory = openShellDir
                    }))
                    {
                        reloadProc?.WaitForExit(3000);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Open-Shell configuration/start failed: {ex.Message}");
            }
        }

        public static string FindPortableBinary(string rootDir, string exeName)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return null;

            string direct = Path.Combine(rootDir, exeName);
            if (File.Exists(direct))
                return direct;

            try
            {
                foreach (string file in Directory.GetFiles(rootDir, exeName, SearchOption.AllDirectories))
                    return file;
            }
            catch { }

            return null;
        }

        public static string BuildWaterfoxOpenCommand(string waterfoxExePath)
        {
            return $"\"{waterfoxExePath}\" -osint -url \"%1\"";
        }

        public static bool IsWaterfoxProgId(string progId)
        {
            if (string.IsNullOrWhiteSpace(progId))
                return false;

            return string.Equals(progId, WaterfoxProgId, StringComparison.OrdinalIgnoreCase) ||
                   progId.StartsWith("WaterfoxURL", StringComparison.OrdinalIgnoreCase) ||
                   progId.StartsWith("WaterfoxHTML", StringComparison.OrdinalIgnoreCase);
        }

        public static void ApplyUserFileAssociations(string baseDirectory, string silentDir)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return;

            RemoveBrokenBrowserEnvVar(broadcast: false);

            string portableDir = Path.Combine(baseDirectory, "PortableApps");
            string waterfoxExe = FindPortableBinary(Path.Combine(portableDir, "Waterfox"), "waterfox.exe");
            string nppExe = FindPortableBinary(Path.Combine(portableDir, "Notepad++"), "notepad++.exe");
            string peazipDir = Path.Combine(portableDir, "PeaZip File Explorer Archiver");
            string peazipExe = FindPortableBinary(peazipDir, "peazip.exe")
                ?? FindPortableBinary(peazipDir, "PeaZip File Explorer Archiver.exe");

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                if (!string.IsNullOrEmpty(waterfoxExe))
                {
                    SetWaterfoxAsDefaultBrowser(waterfoxExe, silentDir);
                }

                if (!string.IsNullOrEmpty(nppExe))
                {
                    RegisterProgId("OpenGFN.NotepadPP", "Notepad++ Document", nppExe);
                    AssociateExtensions("OpenGFN.NotepadPP", silentDir, ".txt", ".log", ".ini", ".cfg", ".json", ".xml", ".vdf");
                }

                if (!string.IsNullOrEmpty(peazipExe))
                {
                    RegisterProgId("OpenGFN.PeaZip", "Archive File", peazipExe);
                    AssociateExtensions("OpenGFN.PeaZip", silentDir, ".zip", ".7z", ".rar", ".tar", ".gz");
                }

                NativeMethods.RefreshShellIcons();
            }
            catch (Exception ex)
            {
                Logger.Warn($"File association setup skipped: {ex.Message}");
            }
        }

        public static DefaultBrowserResult SetWaterfoxAsDefaultBrowser(string baseDirectory)
        {
            RemoveBrokenBrowserEnvVar(broadcast: true);

            if (string.IsNullOrWhiteSpace(baseDirectory))
                return DefaultBrowserResult.WaterfoxNotInstalled;

            string waterfoxExe = FindPortableBinary(Path.Combine(baseDirectory, "PortableApps", "Waterfox"), "waterfox.exe");
            if (string.IsNullOrEmpty(waterfoxExe))
                return DefaultBrowserResult.WaterfoxNotInstalled;

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return DefaultBrowserResult.AppliedSilently;

            DefaultBrowserResult result = SetWaterfoxAsDefaultBrowser(waterfoxExe, Path.Combine(baseDirectory, "SilentApps"));
            NativeMethods.RefreshShellIcons();
            return result;
        }

        public static void OpenWindowsDefaultAppsForWaterfox()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "ms-settings:defaultapps?registeredAppUser=Waterfox",
                    UseShellExecute = true
                });
            }
            catch
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "ms-settings:defaultapps",
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }

        private static DefaultBrowserResult SetWaterfoxAsDefaultBrowser(string waterfoxExe, string silentDir)
        {
            string openCmd = BuildWaterfoxOpenCommand(waterfoxExe);

            // 1. Run Waterfox's own helper.exe /SetAsDefaultAppUser so Waterfox registers its native
            //    signed WaterfoxURL-<hash> / WaterfoxHTML-<hash> ProgIDs and StartMenuInternet entries.
            try
            {
                string waterfoxDir = Path.GetDirectoryName(waterfoxExe);
                string helperExe = !string.IsNullOrEmpty(waterfoxDir)
                    ? Path.Combine(waterfoxDir, "uninstall", "helper.exe")
                    : null;
                if (!string.IsNullOrEmpty(helperExe) && File.Exists(helperExe))
                {
                    using (Process helper = SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = helperExe,
                        Arguments = "/SetAsDefaultAppUser",
                        WorkingDirectory = waterfoxDir,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    }))
                    {
                        helper?.WaitForExit(5000);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Waterfox helper.exe registration skipped: {ex.Message}");
            }

            // 2. Discover native WaterfoxURL-* ProgID if created by helper.exe; otherwise use GFNUnchained.Waterfox.
            string urlProgId = DiscoverWaterfoxUrlProgId() ?? WaterfoxProgId;
            RegisterProgId(urlProgId, "Waterfox URL", waterfoxExe, isUrlProtocol: true, commandOverride: openCmd);
            if (!string.Equals(urlProgId, WaterfoxProgId, StringComparison.OrdinalIgnoreCase))
                RegisterProgId(WaterfoxProgId, "Waterfox Web Browser", waterfoxExe, isUrlProtocol: true, commandOverride: openCmd);

            // 3. Ensure per-user StartMenuInternet + RegisteredApplications so Waterfox appears in Windows 11 Default Apps.
            using (RegistryKey clientKey = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox"))
            {
                clientKey?.SetValue(string.Empty, "Waterfox");
            }
            using (RegistryKey clientIcon = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox\DefaultIcon"))
            {
                clientIcon?.SetValue(string.Empty, $"\"{waterfoxExe}\",0");
            }
            using (RegistryKey clientCmd = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox\shell\open\command"))
            {
                clientCmd?.SetValue(string.Empty, $"\"{waterfoxExe}\"");
            }
            using (RegistryKey capKey = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox\Capabilities"))
            {
                capKey?.SetValue("ApplicationName", "Waterfox");
                capKey?.SetValue("ApplicationDescription", "Waterfox Web Browser");
                capKey?.SetValue("ApplicationIcon", $"\"{waterfoxExe}\",0");
            }
            using (RegistryKey urlAssoc = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox\Capabilities\URLAssociations"))
            {
                urlAssoc?.SetValue("http", urlProgId);
                urlAssoc?.SetValue("https", urlProgId);
            }
            using (RegistryKey fileAssoc = Registry.CurrentUser.CreateSubKey(@"Software\Clients\StartMenuInternet\Waterfox\Capabilities\FileAssociations"))
            {
                fileAssoc?.SetValue(".htm", urlProgId);
                fileAssoc?.SetValue(".html", urlProgId);
            }
            using (RegistryKey regApps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            {
                regApps?.SetValue("Waterfox", @"Software\Clients\StartMenuInternet\Waterfox\Capabilities");
            }

            // 4. Direct HKCU\Software\Classes\http & https fallbacks using -osint -url "%1"
            foreach (string proto in new[] { "http", "https" })
            {
                using (RegistryKey protoKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{proto}"))
                {
                    protoKey?.SetValue("URL Protocol", string.Empty);
                }
                using (RegistryKey protoIcon = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{proto}\DefaultIcon"))
                {
                    protoIcon?.SetValue(string.Empty, $"\"{waterfoxExe}\",0");
                }
                using (RegistryKey protoCmd = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{proto}\shell\open\command"))
                {
                    protoCmd?.SetValue(string.Empty, openCmd);
                }
            }

            // 5. Apply UserChoice hashes via SetUserFTA.exe for http, https, .htm, .html
            AssociateProtocols(urlProgId, silentDir, "http", "https");
            AssociateExtensions(urlProgId, silentDir, ".htm", ".html");

            string activeHttpsProgId = GetCurrentHttpsUserChoiceProgId();
            if (IsWaterfoxProgId(activeHttpsProgId))
            {
                Logger.Success($"Configured Waterfox as default browser ({activeHttpsProgId} -> {waterfoxExe}).");
                return DefaultBrowserResult.AppliedSilently;
            }

            Logger.Warn($"Waterfox registered ({urlProgId}), but Windows kept https default as '{activeHttpsProgId ?? "(none)"}' (Windows 11 UCPD).");
            return DefaultBrowserResult.RegisteredNeedsWindowsSettings;
        }

        private static string DiscoverWaterfoxUrlProgId()
        {
            try
            {
                using (RegistryKey clients = Registry.CurrentUser.OpenSubKey(@"Software\Clients\StartMenuInternet"))
                {
                    if (clients != null)
                    {
                        foreach (string sub in clients.GetSubKeyNames())
                        {
                            if (sub.IndexOf("Waterfox", StringComparison.OrdinalIgnoreCase) < 0)
                                continue;

                            using (RegistryKey urlAssoc = clients.OpenSubKey($@"{sub}\Capabilities\URLAssociations"))
                            {
                                string httpsProg = urlAssoc?.GetValue("https") as string;
                                if (!string.IsNullOrWhiteSpace(httpsProg) &&
                                    !string.Equals(httpsProg, WaterfoxProgId, StringComparison.OrdinalIgnoreCase))
                                {
                                    return httpsProg;
                                }
                            }
                        }
                    }
                }

                using (RegistryKey classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes"))
                {
                    if (classes != null)
                    {
                        foreach (string name in classes.GetSubKeyNames())
                        {
                            if (name.StartsWith("WaterfoxURL-", StringComparison.OrdinalIgnoreCase))
                                return name;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private static string GetCurrentHttpsUserChoiceProgId()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice"))
                {
                    return key?.GetValue("ProgId") as string;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Clears any stale BROWSER environment variable from the current process and HKCU\Environment.
        /// Setting BROWSER to a Windows path (e.g. I:\...\waterfox.exe) breaks CLI OAuth browser launchers
        /// that parse BROWSER using ':' as a POSIX list separator.
        /// </summary>
        public static bool RemoveBrokenBrowserEnvVar(bool broadcast = true)
        {
            Environment.SetEnvironmentVariable("BROWSER", null);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;

            try
            {
                bool deleted = false;
                using (RegistryKey envKey = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (envKey != null && envKey.GetValue("BROWSER") != null)
                    {
                        envKey.DeleteValue("BROWSER", throwOnMissingValue: false);
                        envKey.Flush();
                        deleted = true;
                    }
                }

                if (deleted && broadcast)
                    NativeMethods.BroadcastEnvironmentChange();

                return deleted;
            }
            catch
            {
                return false;
            }
        }

        private static void RegisterProgId(
            string progId,
            string friendlyName,
            string exePath,
            bool isUrlProtocol = false,
            string commandOverride = null)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                key?.SetValue(string.Empty, friendlyName);
                if (isUrlProtocol)
                    key?.SetValue("URL Protocol", string.Empty);
            }
            using (RegistryKey iconKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\DefaultIcon"))
            {
                iconKey?.SetValue(string.Empty, $"\"{exePath}\",0");
            }
            using (RegistryKey cmdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\shell\open\command"))
            {
                cmdKey?.SetValue(string.Empty, commandOverride ?? $"\"{exePath}\" \"%1\"");
            }
        }

        private static void AssociateProtocols(string progId, string silentDir, params string[] protocols)
        {
            string setUserFta = Path.Combine(silentDir, "SetUserFTA.exe");
            if (!File.Exists(setUserFta))
                return;

            foreach (string proto in protocols)
            {
                RunSetUserFta(setUserFta, proto, progId);
            }
        }

        private static void AssociateExtensions(string progId, string silentDir, params string[] extensions)
        {
            string setUserFta = Path.Combine(silentDir, "SetUserFTA.exe");
            bool hasFtaTool = File.Exists(setUserFta);

            foreach (string ext in extensions)
            {
                using (RegistryKey extKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}"))
                {
                    extKey?.SetValue(string.Empty, progId);
                }

                if (hasFtaTool)
                {
                    RunSetUserFta(setUserFta, ext, progId);
                }
            }
        }

        private static void RunSetUserFta(string setUserFta, string extensionOrProtocol, string progId)
        {
            try
            {
                using (Process p = SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = setUserFta,
                    Arguments = $"{extensionOrProtocol} {progId}",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }))
                {
                    if (p != null)
                    {
                        p.WaitForExit(3000);
                        if (p.ExitCode != 0)
                        {
                            string err = (p.StandardError.ReadToEnd() + " " + p.StandardOutput.ReadToEnd()).Trim();
                            if (!string.IsNullOrEmpty(err))
                                Logger.Warn($"SetUserFTA ({extensionOrProtocol} -> {progId}): {err}");
                        }
                    }
                }
            }
            catch { }
        }

        private static async Task<List<SilentAppEntry>> LoadManifestAsync(string manifestUrl)
        {
            if (!DefaultManifests.IsUnconfiguredPlaceholderUrl(manifestUrl))
            {
                try
                {
                    string json = await Http.GetStringAsync(manifestUrl);
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(List<SilentAppEntry>));
                        var list = (List<SilentAppEntry>)serializer.ReadObject(ms);
                        if (list != null && list.Count > 0)
                            return list;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Using built-in silent apps manifest ({ex.Message}).");
                }
            }

            return DefaultManifests.GetDefaultSilentApps();
        }

        private static async Task<long> DownloadFileAsync(string url, string destinationPath)
        {
            string temp = destinationPath + ".tmp";
            long bytes = 0;
            using (HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                using (Stream input = await resp.Content.ReadAsStreamAsync())
                using (FileStream output = File.Create(temp))
                {
                    await input.CopyToAsync(output);
                    bytes = output.Length;
                }
            }

            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(temp, destinationPath);
            return bytes;
        }
    }
}
