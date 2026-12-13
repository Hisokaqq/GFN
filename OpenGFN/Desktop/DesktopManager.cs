using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenGFN.Core;
using OpenGFN.Installers;
using OpenGFN.Steam;

namespace OpenGFN.Desktop
{
    internal static class DesktopManager
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

        public static void EnforceDarkModeAndClassicMenu()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    key?.SetValue("AppsUseLightTheme", 0, RegistryValueKind.DWord);
                    key?.SetValue("SystemUsesLightTheme", 0, RegistryValueKind.DWord);
                }

                // Enable classic Windows 10 right-click context menu on Windows 11/Server shells
                using (RegistryKey menuKey = Registry.CurrentUser.CreateSubKey(
                    @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32"))
                {
                    menuKey?.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not apply theme/context menu preferences: {ex.Message}");
            }
        }

        public static async Task InstallAndStartDesktopShellAsync(
            string baseDirectory,
            string desktopManifestUrl,
            CancellationToken token)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            EnforceDarkModeAndClassicMenu();

            List<DesktopShellEntry> shells = await LoadDesktopManifestAsync(desktopManifestUrl);

            // Close any existing GFN CustomExplorer processes before updating shell
            foreach (Process p in Process.GetProcessesByName("CustomExplorer"))
            {
                try { p.Kill(); } catch { }
                finally { p.Dispose(); }
            }

            string launchedShellExe = null;
            string launchedShellDir = null;

            foreach (DesktopShellEntry shell in shells)
            {
                if (shell == null || string.IsNullOrWhiteSpace(shell.Name) || string.IsNullOrWhiteSpace(shell.Url))
                    continue;

                try
                {
                    string appDir = Path.Combine(baseDirectory, shell.Name);
                    string markerFile = Path.Combine(appDir, ".version");
                    string remoteId = Path.GetFileName(new Uri(shell.Url).AbsolutePath);

                    bool needsInstall = !Directory.Exists(appDir) ||
                                        !File.Exists(markerFile) ||
                                        !string.Equals(File.ReadAllText(markerFile).Trim(), remoteId, StringComparison.OrdinalIgnoreCase);

                    if (needsInstall)
                    {
                        Logger.Info($"Installing desktop shell package: {shell.Name}...");
                        if (Directory.Exists(appDir))
                        {
                            try { Directory.Delete(appDir, recursive: true); } catch { }
                        }
                        Directory.CreateDirectory(appDir);

                        string tempZip = Path.Combine(baseDirectory, $"{shell.Name}_temp.zip");
                        using (HttpResponseMessage resp = await Http.GetAsync(shell.Url, HttpCompletionOption.ResponseHeadersRead, token))
                        {
                            resp.EnsureSuccessStatusCode();
                            using (Stream input = await resp.Content.ReadAsStreamAsync())
                            using (FileStream output = File.Create(tempZip))
                            {
                                await input.CopyToAsync(output);
                            }
                        }

                        ZipFile.ExtractToDirectory(tempZip, appDir);
                        File.Delete(tempZip);
                        File.WriteAllText(markerFile, remoteId);
                    }

                    if (string.Equals(shell.Run, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        string exePath = Path.Combine(appDir, shell.ExeName);
                        if (File.Exists(exePath))
                        {
                            Logger.Info($"Starting desktop shell: {exePath}");
                            SteamDetach.StartClean(new ProcessStartInfo
                            {
                                FileName = exePath,
                                WorkingDirectory = appDir
                            });
                            launchedShellExe = exePath;
                            launchedShellDir = appDir;
                            _ = CloseStartHookWindowAsync(token);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Custom desktop shell '{shell.Name}' failed ({ex.Message}); falling back to explorer.exe.");
                }
            }

            if (launchedShellExe == null)
            {
                EnsureExplorerRunning();
            }

            _ = RunDesktopWatchdogAsync(launchedShellExe, launchedShellDir, token);
        }

        private static async Task CloseStartHookWindowAsync(CancellationToken token)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !token.IsCancellationRequested)
            {
                IntPtr hwnd = NativeMethods.FindWindow(null, "StartHookWindow");
                if (hwnd != IntPtr.Zero)
                {
                    NativeMethods.SendMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    Logger.Info("Closed StartHookWindow.");
                    return;
                }
                await Task.Delay(250, token);
            }
        }

        private static async Task RunDesktopWatchdogAsync(string customShellExe, string customShellDir, CancellationToken token)
        {
            bool announced = false;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(5000, token);
                    if (IsDesktopAvailable())
                    {
                        if (!announced)
                        {
                            Logger.Success("Desktop shell is active and available.");
                            announced = true;
                        }
                        continue;
                    }

                    announced = false;
                    if (!string.IsNullOrEmpty(customShellExe) && File.Exists(customShellExe))
                    {
                        Logger.Warn($"Desktop shell not detected; restarting {Path.GetFileName(customShellExe)}...");
                        SteamDetach.StartClean(new ProcessStartInfo
                        {
                            FileName = customShellExe,
                            WorkingDirectory = customShellDir
                        });
                    }
                    else
                    {
                        EnsureExplorerRunning();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public static void EnsureExplorerRunning()
        {
            if (IsDesktopAvailable())
                return;

            string explorerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");

            SteamDetach.StartClean(new ProcessStartInfo
            {
                FileName = explorerPath
            });
        }

        public static bool IsDesktopAvailable()
        {
            var explorerIds = new HashSet<uint>();
            foreach (Process proc in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!proc.HasExited)
                        explorerIds.Add((uint)proc.Id);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            if (explorerIds.Count == 0)
                return false;

            return IsVisibleExplorerWindow("Progman", explorerIds) &&
                   IsVisibleExplorerWindow("Shell_TrayWnd", explorerIds);
        }

        private static bool IsVisibleExplorerWindow(string className, HashSet<uint> explorerIds)
        {
            IntPtr hwnd = NativeMethods.FindWindow(className, null);
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd))
                return false;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            return explorerIds.Contains(pid);
        }

        public static async Task RunCustomExplorerCloserAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(500, token);
                    IntPtr hwnd = NativeMethods.FindWindow(null, "CustomExplorer");
                    if (hwnd != IntPtr.Zero)
                    {
                        NativeMethods.SendMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        Logger.Info("Closed GeForce NOW CustomExplorer window.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public static void CreateDesktopAndStartShortcuts(string exePath)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs");
            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                string startShortcut = Path.Combine(startMenuDir, "OpenGFN Settings.lnk");
                NativeMethods.CreateShortcut(
                    startShortcut,
                    exePath,
                    Path.GetDirectoryName(exePath),
                    "--settings",
                    exePath,
                    "Configure OpenGFN Settings");

                string desktopShortcut = Path.Combine(desktopDir, "OpenGFN Settings.lnk");
                if (!File.Exists(desktopShortcut))
                {
                    NativeMethods.CreateShortcut(
                        desktopShortcut,
                        exePath,
                        Path.GetDirectoryName(exePath),
                        "--settings",
                        exePath,
                        "Configure OpenGFN Settings");
                }
            }

            string steamExe = SteamManager.GetSteamExePath();
            if (!string.IsNullOrEmpty(steamExe))
            {
                string steamShortcut = Path.Combine(desktopDir, "Steam.lnk");
                if (!File.Exists(steamShortcut))
                    NativeMethods.CreateShortcut(steamShortcut, steamExe, Path.GetDirectoryName(steamExe));
            }
        }

        public static async Task ApplyWallpaperAsync(string baseDirectory)
        {
            if (Settings.Current.BingWallpaper)
            {
                string bingPath = await DownloadBingWallpaperAsync(baseDirectory);
                if (!string.IsNullOrEmpty(bingPath) && NativeMethods.SetWallpaper(bingPath))
                {
                    Logger.Success("Applied Bing Wallpaper of the Day.");
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(Settings.Current.CustomWallpaperPath) &&
                File.Exists(Settings.Current.CustomWallpaperPath))
            {
                if (NativeMethods.SetWallpaper(Settings.Current.CustomWallpaperPath))
                {
                    Logger.Success($"Applied custom wallpaper: {Settings.Current.CustomWallpaperPath}");
                    return;
                }
            }

            // Default fallback wallpaper (Windows 11 style from SalsaNOW CDN if no custom one is chosen)
            string defaultDir = Path.Combine(baseDirectory, "Wallpapers");
            Directory.CreateDirectory(defaultDir);
            string defaultWall = Path.Combine(defaultDir, "DefaultWallpaper.jpg");

            if (!File.Exists(defaultWall))
            {
                try
                {
                    byte[] bytes = await Http.GetByteArrayAsync(
                        "https://salsanowfiles.work/ExplorerContents/Wallpaper/WallpaperWin11.jpg");
                    File.WriteAllBytes(defaultWall, bytes);
                }
                catch
                {
                }
            }

            if (File.Exists(defaultWall))
                NativeMethods.SetWallpaper(defaultWall);
        }

        private static async Task<List<DesktopShellEntry>> LoadDesktopManifestAsync(string manifestUrl)
        {
            if (!DefaultManifests.IsUnconfiguredPlaceholderUrl(manifestUrl))
            {
                try
                {
                    string json = await Http.GetStringAsync(manifestUrl);
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(List<DesktopShellEntry>));
                        var list = (List<DesktopShellEntry>)serializer.ReadObject(ms);
                        if (list != null && list.Count > 0)
                            return list;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Using built-in desktop shell manifest ({ex.Message}).");
                }
            }

            return DefaultManifests.GetDefaultDesktopShells();
        }

        private static async Task<string> DownloadBingWallpaperAsync(string baseDirectory)
        {
            try
            {
                string apiJson = await Http.GetStringAsync(
                    "https://www.bing.com/HPImageArchive.aspx?format=js&idx=0&n=1&mkt=en-US");
                Match m = Regex.Match(apiJson, "\"urlbase\"\\s*:\\s*\"([^\"]+)\"");
                string suffix = m.Success
                    ? m.Groups[1].Value.Replace("\\/", "/") + "_UHD.jpg"
                    : null;

                if (string.IsNullOrEmpty(suffix))
                {
                    Match mFallback = Regex.Match(apiJson, "\"url\"\\s*:\\s*\"([^\"]+)\"");
                    if (!mFallback.Success)
                        return null;
                    suffix = mFallback.Groups[1].Value.Replace("\\/", "/");
                }

                string imageUrl = "https://www.bing.com" + suffix;
                string dir = Path.Combine(baseDirectory, "Wallpapers");
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, "bing_today.jpg");
                string temp = target + ".tmp";

                byte[] bytes = await Http.GetByteArrayAsync(imageUrl);
                File.WriteAllBytes(temp, bytes);
                File.Copy(temp, target, overwrite: true);
                File.Delete(temp);
                return target;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Bing wallpaper download failed: {ex.Message}");
                return null;
            }
        }
    }
}
