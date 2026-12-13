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
    internal static class SilentAppInstaller
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        public static async Task InstallAndConfigureAsync(string baseDirectory, string manifestUrl)
        {
            string silentDir = Path.Combine(baseDirectory, "SilentApps");
            Directory.CreateDirectory(silentDir);

            ConfigureEnvironmentPaths(baseDirectory);

            List<SilentAppEntry> apps = await LoadManifestAsync(manifestUrl);
            CleanupObsoleteEntries(silentDir, apps);

            await Task.WhenAll(apps.Select(app => InstallSingleSilentAsync(app, silentDir)));

            StartOpenShellIfPresent(silentDir);
            ApplyUserFileAssociations(baseDirectory, silentDir);
            Logger.Success("Silent background tools configured.");
        }

        public static void ConfigureEnvironmentPaths(string baseDirectory)
        {
            string dotnetRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "dotnet");
            string powershellRoot = Path.Combine(baseDirectory, "SilentApps", "Powershell");

            Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);
            Environment.SetEnvironmentVariable("POWERSHELL_ROOT", powershellRoot);

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            currentPath = AddPathIfMissing(currentPath, dotnetRoot);
            currentPath = AddPathIfMissing(currentPath, powershellRoot);
            Environment.SetEnvironmentVariable("PATH", currentPath);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey envKey = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (envKey != null)
                    {
                        envKey.SetValue("DOTNET_ROOT", dotnetRoot, RegistryValueKind.String);
                        envKey.SetValue("POWERSHELL_ROOT", powershellRoot, RegistryValueKind.String);

                        string userPath = envKey.GetValue("Path", string.Empty)?.ToString() ?? string.Empty;
                        userPath = AddPathIfMissing(userPath, dotnetRoot);
                        userPath = AddPathIfMissing(userPath, powershellRoot);
                        envKey.SetValue("Path", userPath, RegistryValueKind.ExpandString);
                        envKey.Flush();
                    }
                }

                NativeMethods.BroadcastEnvironmentChange();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not persist HKCU\\Environment PATH: {ex.Message}");
            }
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
                        await DownloadFileAsync(app.Url, zipPath);
                        ZipFile.ExtractToDirectory(zipPath, appDir);
                        File.Delete(zipPath);
                        File.WriteAllText(marker, versionKey);
                    }

                    string exePath = Path.Combine(appDir, $"{app.FileName}.{app.FileExtension}");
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
                        await DownloadFileAsync(app.Url, filePath);
                        File.WriteAllText(marker, versionKey);
                    }

                    if (shouldRun && File.Exists(filePath) && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = filePath, WorkingDirectory = silentDir });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Silent tool '{app.Name}' install failed: {ex.Message}");
            }
        }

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

        private static void StartOpenShellIfPresent(string silentDir)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string openShellExe = Path.Combine(silentDir, "Open-Shell", "StartMenu.exe");
            if (!File.Exists(openShellExe))
                return;

            Process[] running = Process.GetProcessesByName("StartMenu");
            bool alreadyRunning = running.Length > 0;
            foreach (Process p in running) p.Dispose();

            if (!alreadyRunning)
            {
                try
                {
                    SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = openShellExe,
                        WorkingDirectory = Path.GetDirectoryName(openShellExe)
                    });
                    Logger.Info("Started Open-Shell Start Menu.");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Open-Shell start failed: {ex.Message}");
                }
            }
        }

        private static void ApplyUserFileAssociations(string baseDirectory, string silentDir)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string portableDir = Path.Combine(baseDirectory, "PortableApps");
            string nppExe = Path.Combine(portableDir, "Notepad++", "notepad++.exe");
            string peazipExe = Path.Combine(portableDir, "PeaZip File Explorer Archiver", "PeaZip File Explorer Archiver.exe");

            try
            {
                if (File.Exists(nppExe))
                {
                    RegisterProgId("OpenGFN.NotepadPP", "Notepad++ Document", nppExe);
                    AssociateExtensions("OpenGFN.NotepadPP", silentDir, ".txt", ".log", ".ini", ".cfg", ".json", ".xml", ".vdf");
                }

                if (File.Exists(peazipExe))
                {
                    RegisterProgId("OpenGFN.PeaZip", "Archive File", peazipExe);
                    AssociateExtensions("OpenGFN.PeaZip", silentDir, ".zip", ".7z", ".rar", ".tar", ".gz");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"File association setup skipped: {ex.Message}");
            }
        }

        private static void RegisterProgId(string progId, string friendlyName, string exePath)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
            {
                key?.SetValue(string.Empty, friendlyName);
            }
            using (RegistryKey iconKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\DefaultIcon"))
            {
                iconKey?.SetValue(string.Empty, $"\"{exePath}\",0");
            }
            using (RegistryKey cmdKey = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}\shell\open\command"))
            {
                cmdKey?.SetValue(string.Empty, $"\"{exePath}\" \"%1\"");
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
                    try
                    {
                        using (Process p = SteamDetach.StartClean(new ProcessStartInfo
                        {
                            FileName = setUserFta,
                            Arguments = $"{ext} {progId}",
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden
                        }))
                        {
                            p?.WaitForExit(2000);
                        }
                    }
                    catch { }
                }
            }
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

        private static async Task DownloadFileAsync(string url, string destinationPath)
        {
            string temp = destinationPath + ".tmp";
            using (HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                using (Stream input = await resp.Content.ReadAsStreamAsync())
                using (FileStream output = File.Create(temp))
                {
                    await input.CopyToAsync(output);
                }
            }

            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(temp, destinationPath);
        }
    }
}
