using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Installers
{
    internal static class AppInstaller
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(3)
        };

        public static async Task<AppEntry> InstallAllAsync(
            string appsRootDir,
            string manifestUrl,
            string customAppsJsonPath,
            bool useBuiltInFallback = true)
        {
            Directory.CreateDirectory(appsRootDir);
            var apps = new List<AppEntry>();

            if (!DefaultManifests.IsUnconfiguredPlaceholderUrl(manifestUrl))
            {
                try
                {
                    string json = await Http.GetStringAsync(manifestUrl);
                    List<AppEntry> remoteApps = DeserializeList(json);
                    if (remoteApps != null)
                        apps.AddRange(remoteApps);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Remote apps manifest failed ({manifestUrl}): {ex.Message}");
                }
            }

            if (apps.Count == 0 && useBuiltInFallback && string.IsNullOrWhiteSpace(customAppsJsonPath))
            {
                apps.AddRange(DefaultManifests.GetDefaultDesktopApps());
                Logger.Info($"Using built-in manifest ({apps.Count} preconfigured desktop apps).");
            }

            if (!string.IsNullOrWhiteSpace(customAppsJsonPath) && File.Exists(customAppsJsonPath))
            {
                try
                {
                    string localJson = File.ReadAllText(customAppsJsonPath, Encoding.UTF8);
                    List<AppEntry> localApps = DeserializeList(localJson);
                    if (localApps != null)
                    {
                        apps.AddRange(localApps);
                        Logger.Info($"Loaded {localApps.Count} custom app(s) from {customAppsJsonPath}");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error($"Custom apps JSON error: {ex.Message}");
                }
            }

            AppEntry salsaSteamEntry = apps.FirstOrDefault(SalsaSteamManager.IsSalsaSteamEntry);
            List<AppEntry> standardApps = apps.Where(a => !SalsaSteamManager.IsSalsaSteamEntry(a)).ToList();

            if (standardApps.Count == 0)
            {
                Logger.Warn("No standard desktop apps in manifest to install.");
                return salsaSteamEntry;
            }

            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            IEnumerable<Task> tasks = standardApps.Select(app => InstallSingleAsync(app, appsRootDir, desktopDir));
            await Task.WhenAll(tasks);
            Logger.Success("Desktop app installation pass complete.");

            return salsaSteamEntry;
        }

        private static async Task InstallSingleAsync(AppEntry app, string appsRootDir, string desktopDir)
        {
            if (app == null || string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Url))
                return;

            var sw = Stopwatch.StartNew();
            long downloadedBytes = 0;
            string note = "cached";

            try
            {
                string ext = (app.FileExtension ?? string.Empty).Trim().ToLowerInvariant();
                string shortcutPath = Path.Combine(desktopDir, $"{app.Name}.lnk");
                string appDir = Path.Combine(appsRootDir, app.Name);
                string versionKey = string.IsNullOrWhiteSpace(app.Version) ? "1.0.0" : app.Version.Trim();
                bool shouldRun = string.Equals(app.Run, "true", StringComparison.OrdinalIgnoreCase);

                if (ext == "exe")
                {
                    string exePath = Path.Combine(appsRootDir, app.ExeName);
                    string markerPath = exePath + ".version";

                    if (!File.Exists(exePath) || NeedsUpdate(markerPath, versionKey))
                    {
                        Logger.Info($"Downloading {app.Name} ({versionKey})...");
                        (bool swapped, long bytes) = await DownloadAndSwapAsync(app.Url, exePath);
                        downloadedBytes = bytes;
                        note = "downloaded";
                        if (swapped)
                            File.WriteAllText(markerPath, versionKey);
                        Logger.Info($"Installed {app.Name} in {BootProfiler.FormatDuration(sw.Elapsed)} ({BootProfiler.FormatSizeWithGb(downloadedBytes)}).");
                    }
                    else
                    {
                        Logger.Info($"{app.Name} is up to date.");
                    }

                    EnsureShortcut(shortcutPath, exePath, appsRootDir);
                    if (shouldRun && File.Exists(exePath))
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = exePath, WorkingDirectory = appsRootDir });
                    return;
                }

                if (ext == "zip")
                {
                    string exePath = Path.Combine(appDir, app.ExeName);
                    string markerPath = Path.Combine(appDir, ".version");

                    if (!Directory.Exists(appDir) || NeedsUpdate(markerPath, versionKey))
                    {
                        Logger.Info($"Installing/updating {app.Name} ({versionKey})...");
                        if (Directory.Exists(appDir))
                            SafeDeleteDirectory(appDir);

                        string zipPath = appDir + ".zip";
                        (_, long bytes) = await DownloadAndSwapAsync(app.Url, zipPath);
                        downloadedBytes = bytes;
                        note = "downloaded+extracted";
                        ZipFile.ExtractToDirectory(zipPath, appDir);
                        File.Delete(zipPath);
                        File.WriteAllText(markerPath, versionKey);
                        Logger.Info($"Installed {app.Name} in {BootProfiler.FormatDuration(sw.Elapsed)} ({BootProfiler.FormatSizeWithGb(downloadedBytes)}).");
                    }
                    else
                    {
                        Logger.Info($"{app.Name} is up to date.");
                    }

                    string resolvedExe = ResolveExtractedExe(appDir, app.ExeName);
                    if (!string.IsNullOrEmpty(resolvedExe))
                    {
                        EnsureShortcut(shortcutPath, resolvedExe, Path.GetDirectoryName(resolvedExe));
                        if (shouldRun)
                            SteamDetach.StartClean(new ProcessStartInfo { FileName = resolvedExe, WorkingDirectory = Path.GetDirectoryName(resolvedExe) });
                    }
                    return;
                }

                if (ext == "winrust")
                {
                    string markerPath = Path.Combine(appDir, ".version");
                    string primaryExe = Path.Combine(appDir, string.IsNullOrWhiteSpace(app.ExeName) ? "rust-explorer.exe" : app.ExeName);

                    if (!Directory.Exists(appDir) || !File.Exists(primaryExe) || NeedsUpdate(markerPath, versionKey))
                    {
                        Logger.Info($"Installing/updating {app.Name} portable apps ({versionKey})...");
                        if (Directory.Exists(appDir))
                            SafeDeleteDirectory(appDir);

                        string installerPath = appDir + ".installer.exe";
                        (_, long bytes) = await DownloadAndSwapAsync(app.Url, installerPath);
                        downloadedBytes = bytes;
                        note = "downloaded+extracted";
                        try
                        {
                            int extracted = WinRustPayloadExtractor.ExtractPortableApps(installerPath, appDir);
                            File.WriteAllText(markerPath, versionKey);
                            Logger.Info($"Installed {app.Name} ({extracted} non-admin portable binaries) in {BootProfiler.FormatDuration(sw.Elapsed)} ({BootProfiler.FormatSizeWithGb(downloadedBytes)}).");
                        }
                        finally
                        {
                            try { if (File.Exists(installerPath)) File.Delete(installerPath); } catch { }
                        }
                    }
                    else
                    {
                        Logger.Info($"{app.Name} is up to date.");
                    }

                    foreach (WinRustShortcutSpec spec in WinRustPayloadExtractor.DesktopShortcuts)
                    {
                        string targetExe = Path.Combine(appDir, spec.ExeName);
                        if (!File.Exists(targetExe))
                            continue;
                        string specShortcutPath = Path.Combine(desktopDir, $"{spec.Name}.lnk");
                        EnsureShortcut(specShortcutPath, targetExe, appDir, spec.Arguments, spec.IconIndex);
                    }

                    if (shouldRun && File.Exists(primaryExe))
                        SteamDetach.StartClean(new ProcessStartInfo { FileName = primaryExe, WorkingDirectory = appDir });
                }
            }
            catch (Exception ex)
            {
                note = "failed";
                Logger.Error($"{app.Name} install failed: {ex.Message}");
            }
            finally
            {
                sw.Stop();
                BootProfiler.RecordItem($"App: {app.Name}", sw.Elapsed, downloadedBytes, note);
            }
        }

        private static string ResolveExtractedExe(string appDir, string exeName)
        {
            string direct = Path.Combine(appDir, exeName);
            if (File.Exists(direct))
                return direct;

            if (!Directory.Exists(appDir))
                return null;

            return Directory.GetFiles(appDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
        }

        private static async Task<(bool Swapped, long Bytes)> DownloadAndSwapAsync(string url, string destinationPath)
        {
            string tempPath = destinationPath + ".tmp";
            long bytes = 0;
            using (HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                using (Stream input = await response.Content.ReadAsStreamAsync())
                using (FileStream output = File.Create(tempPath))
                {
                    await input.CopyToAsync(output);
                    bytes = output.Length;
                }
            }

            for (int attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    if (File.Exists(destinationPath))
                        File.Delete(destinationPath);
                    File.Move(tempPath, destinationPath);
                    return (true, bytes);
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 4)
                {
                    await Task.Delay(500);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    try { File.Delete(tempPath); } catch { }
                    if (!File.Exists(destinationPath))
                        throw;
                    Logger.Warn($"{Path.GetFileName(destinationPath)} is currently in use; keeping existing binary.");
                    return (false, bytes);
                }
            }

            return (false, bytes);
        }

        private static bool NeedsUpdate(string markerPath, string targetVersion)
        {
            if (!File.Exists(markerPath))
                return true;

            string current = File.ReadAllText(markerPath).Trim();
            return !string.Equals(current, targetVersion, StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureShortcut(
            string shortcutPath,
            string targetPath,
            string workingDir,
            string arguments = null,
            int iconIndex = 0)
        {
            if (!File.Exists(targetPath))
                return;

            bool needsCreate = !File.Exists(shortcutPath);
            if (!needsCreate)
            {
                string currentTarget = NativeMethods.GetShortcutTarget(shortcutPath);
                if (string.IsNullOrWhiteSpace(currentTarget) ||
                    !File.Exists(currentTarget) ||
                    !string.Equals(Path.GetFullPath(currentTarget).TrimEnd('\\'), Path.GetFullPath(targetPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    needsCreate = true;
                    try { File.Delete(shortcutPath); } catch { }
                }
            }

            if (needsCreate)
                NativeMethods.CreateShortcut(shortcutPath, targetPath, workingDir, arguments: arguments, iconLocation: targetPath, iconIndex: iconIndex);
        }

        private static void SafeDeleteDirectory(string path)
        {
            try
            {
                Directory.Delete(path, true);
            }
            catch
            {
            }
        }

        private static List<AppEntry> DeserializeList(string json)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                var serializer = new DataContractJsonSerializer(typeof(List<AppEntry>));
                return (List<AppEntry>)serializer.ReadObject(ms);
            }
        }
    }
}
