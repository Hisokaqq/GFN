using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

        private const string SignatureWallpaperUrl =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/assets/wallpaper.jpg";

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

                var shellWatch = Stopwatch.StartNew();
                long shellBytes = 0;
                string shellNote = "cached";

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
                        Logger.Info($"Installing desktop shell engine: {shell.Name}...");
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
                                shellBytes = output.Length;
                            }
                        }

                        ZipFile.ExtractToDirectory(tempZip, appDir);
                        File.Delete(tempZip);
                        File.WriteAllText(markerFile, remoteId);
                        shellNote = "downloaded+extracted";
                        Logger.Info($"Installed desktop shell {shell.Name} in {BootProfiler.FormatDuration(shellWatch.Elapsed)} ({BootProfiler.FormatSizeWithGb(shellBytes)}).");
                    }

                    // Purge any bundled SalsaNOW wallpaper images inside the extracted shell package
                    PurgeBundledLegacyWallpapers(appDir);
                    await SyncShellWallpaperAsync(baseDirectory, appDir);

                    if (string.Equals(shell.Run, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        string exePath = Path.Combine(appDir, shell.ExeName);
                        if (File.Exists(exePath))
                        {
                            string shellProcName = Path.GetFileNameWithoutExtension(exePath);
                            if (!IsProcessRunning(shellProcName))
                            {
                                Logger.Info($"Starting GFN Unchained desktop shell: {exePath}");
                                SteamDetach.StartClean(new ProcessStartInfo
                                {
                                    FileName = exePath,
                                    WorkingDirectory = appDir
                                });
                            }
                            else
                            {
                                Logger.Info($"Desktop shell '{shellProcName}' is already running.");
                            }

                            launchedShellExe = exePath;
                            launchedShellDir = appDir;
                            _ = LaunchTaskbarFixerIfPresentAsync(appDir, token);
                            _ = CloseStartHookWindowAsync(token);
                        }
                    }
                }
                catch (Exception ex)
                {
                    shellNote = "failed";
                    Logger.Warn($"Custom desktop shell '{shell.Name}' failed ({ex.Message}); falling back to explorer.exe.");
                }
                finally
                {
                    shellWatch.Stop();
                    BootProfiler.RecordItem($"Shell: {shell.Name}", shellWatch.Elapsed, shellBytes, shellNote);
                }
            }

            if (launchedShellExe == null)
            {
                EnsureExplorerRunning();
            }

            _ = RunDesktopWatchdogAsync(launchedShellExe, launchedShellDir, token);
        }

        private static void PurgeBundledLegacyWallpapers(string shellDir)
        {
            if (!Directory.Exists(shellDir))
                return;

            try
            {
                foreach (string img in Directory.GetFiles(shellDir, "*.*", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(img);
                    if (name.IndexOf("Salsa", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("WallpaperWin11", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        string.Equals(name, "wallpaper.jpga", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(img); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        private static async Task SyncShellWallpaperAsync(string baseDirectory, string shellDir)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) || string.IsNullOrWhiteSpace(shellDir) || !Directory.Exists(shellDir))
                return;

            string shellConfig = Path.Combine(shellDir, "WinXShell.jcfg");
            string shellWallpaper = Path.Combine(shellDir, "wallpaper.jpg");
            if (!File.Exists(shellConfig) && !File.Exists(shellWallpaper))
                return;

            try
            {
                string wallDir = Path.Combine(baseDirectory, "Wallpapers");
                Directory.CreateDirectory(wallDir);

                string sourceWallpaper = null;
                if (!string.IsNullOrWhiteSpace(Settings.Current.CustomWallpaperPath) &&
                    File.Exists(Settings.Current.CustomWallpaperPath))
                {
                    sourceWallpaper = Settings.Current.CustomWallpaperPath;
                }
                else
                {
                    sourceWallpaper = await EnsureSignatureWallpaperAsync(wallDir);
                }

                if (!string.IsNullOrEmpty(sourceWallpaper) && File.Exists(sourceWallpaper))
                {
                    File.Copy(sourceWallpaper, shellWallpaper, overwrite: true);
                }
            }
            catch
            {
            }
        }

        private static async Task LaunchTaskbarFixerIfPresentAsync(string shellDir, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(shellDir))
                return;

            string fixerExe = Path.Combine(shellDir, "WSSolution.exe");
            if (!File.Exists(fixerExe))
                return;

            try
            {
                await Task.Delay(1500, token);
                if (!IsProcessRunning("WSSolution"))
                {
                    SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = fixerExe,
                        WorkingDirectory = shellDir
                    });
                    Logger.Info("Started WinXShell taskbar helper (WSSolution.exe).");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not start WSSolution.exe: {ex.Message}");
            }
        }

        private static bool IsProcessRunning(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return false;

            Process[] procs = Process.GetProcessesByName(processName);
            bool alive = false;
            foreach (Process p in procs)
            {
                try
                {
                    if (!p.HasExited)
                        alive = true;
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
            return alive;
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
                    if (IsDesktopAvailable(customShellExe))
                    {
                        if (!announced)
                        {
                            Logger.Success("GFN Unchained desktop shell is active.");
                            announced = true;
                        }
                        continue;
                    }

                    announced = false;
                    if (!string.IsNullOrEmpty(customShellExe) && File.Exists(customShellExe))
                    {
                        string shellProcName = Path.GetFileNameWithoutExtension(customShellExe);
                        if (!IsProcessRunning(shellProcName))
                        {
                            Logger.Warn($"Desktop shell not detected; restarting {Path.GetFileName(customShellExe)}...");
                            SteamDetach.StartClean(new ProcessStartInfo
                            {
                                FileName = customShellExe,
                                WorkingDirectory = customShellDir
                            });
                        }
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

        public static bool IsDesktopAvailable(string customShellExe = null)
        {
            var shellNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "explorer",
                "WinXShell"
            };

            if (!string.IsNullOrWhiteSpace(customShellExe))
            {
                string customName = Path.GetFileNameWithoutExtension(customShellExe);
                if (!string.IsNullOrWhiteSpace(customName))
                    shellNames.Add(customName);
            }

            var shellIds = new HashSet<uint>();
            foreach (string procName in shellNames)
            {
                foreach (Process proc in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        if (!proc.HasExited)
                            shellIds.Add((uint)proc.Id);
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }

            if (shellIds.Count == 0)
                return false;

            return IsVisibleExplorerWindow("Progman", shellIds) &&
                   IsVisibleExplorerWindow("Shell_TrayWnd", shellIds);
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

            // Clean up legacy OpenGFN / SalsaSteam shortcut names
            string[] legacyShortcuts =
            {
                Path.Combine(desktopDir, "OpenGFN Settings.lnk"),
                Path.Combine(startMenuDir, "OpenGFN Settings.lnk"),
                Path.Combine(desktopDir, "SalsaSteam 64-bit.lnk"),
                Path.Combine(desktopDir, "Heroic Launcher Epic Games Alternative.lnk")
            };
            foreach (string old in legacyShortcuts)
            {
                try { if (File.Exists(old)) File.Delete(old); } catch { }
            }

            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                string startShortcut = Path.Combine(startMenuDir, "GFN Unchained Hub.lnk");
                NativeMethods.CreateShortcut(
                    startShortcut,
                    exePath,
                    Path.GetDirectoryName(exePath),
                    "--settings",
                    exePath,
                    "Open GFN Unchained Control Hub");

                string desktopShortcut = Path.Combine(desktopDir, "GFN Unchained Hub.lnk");
                NativeMethods.CreateShortcut(
                    desktopShortcut,
                    exePath,
                    Path.GetDirectoryName(exePath),
                    "--settings",
                    exePath,
                    "Open GFN Unchained Control Hub");
            }

            string steamExe = SteamManager.GetSteamExePath();
            if (!string.IsNullOrEmpty(steamExe))
            {
                string steamShortcut = Path.Combine(desktopDir, "Steam.lnk");
                if (!File.Exists(steamShortcut))
                    NativeMethods.CreateShortcut(steamShortcut, steamExe, Path.GetDirectoryName(steamExe));
            }
        }

        public static async Task ApplyWallpaperAsync(string baseDirectory, CancellationToken token = default)
        {
            string wallDir = Path.Combine(baseDirectory, "Wallpapers");
            Directory.CreateDirectory(wallDir);

            // Remove old cached SalsaNOW DefaultWallpaper.jpg if present
            string legacyWall = Path.Combine(wallDir, "DefaultWallpaper.jpg");
            try { if (File.Exists(legacyWall)) File.Delete(legacyWall); } catch { }

            string chosenWallpaper = null;

            if (Settings.Current.BingWallpaper)
            {
                chosenWallpaper = await DownloadBingWallpaperAsync(wallDir);
            }
            else if (!string.IsNullOrWhiteSpace(Settings.Current.CustomWallpaperPath) &&
                     File.Exists(Settings.Current.CustomWallpaperPath))
            {
                chosenWallpaper = Settings.Current.CustomWallpaperPath;
            }

            if (string.IsNullOrEmpty(chosenWallpaper))
            {
                chosenWallpaper = await EnsureSignatureWallpaperAsync(wallDir);
            }

            if (!string.IsNullOrEmpty(chosenWallpaper) && File.Exists(chosenWallpaper))
            {
                try
                {
                    string winXShellDir = Path.Combine(baseDirectory, "WinXShell");
                    if (Directory.Exists(winXShellDir))
                        File.Copy(chosenWallpaper, Path.Combine(winXShellDir, "wallpaper.jpg"), overwrite: true);
                }
                catch
                {
                }

                SetWallpaperAndRegistry(chosenWallpaper);
                Logger.Success($"Applied GFN Unchained wallpaper: {Path.GetFileName(chosenWallpaper)}");

                // Re-enforce wallpaper shortly after shell startup so shell init never overrides it
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    _ = EnforceWallpaperAfterShellInitAsync(chosenWallpaper, token);
                }
            }
        }

        private static void SetWallpaperAndRegistry(string path)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop"))
                {
                    key?.SetValue("Wallpaper", path, RegistryValueKind.String);
                    key?.SetValue("WallpaperStyle", "10", RegistryValueKind.String); // Fill
                    key?.SetValue("TileWallpaper", "0", RegistryValueKind.String);
                }
            }
            catch
            {
            }

            NativeMethods.SetWallpaper(path);
        }

        private static async Task EnforceWallpaperAfterShellInitAsync(string wallpaperPath, CancellationToken token)
        {
            int[] delaysMs = { 2500, 6000, 12000 };
            foreach (int delay in delaysMs)
            {
                try
                {
                    await Task.Delay(delay, token);
                    if (File.Exists(wallpaperPath))
                        SetWallpaperAndRegistry(wallpaperPath);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }
            }
        }

        private static async Task<string> EnsureSignatureWallpaperAsync(string wallDir)
        {
            string sigPath = Path.Combine(wallDir, "GFNUnchained_Signature.jpg");
            if (!File.Exists(sigPath))
            {
                try
                {
                    byte[] bytes = await Http.GetByteArrayAsync(SignatureWallpaperUrl);
                    if (bytes != null && bytes.Length > 4096)
                    {
                        File.WriteAllBytes(sigPath, bytes);
                        return sigPath;
                    }
                }
                catch
                {
                }

                // Procedural GDI+ 1920x1080 dark cyber-emerald fallback wallpaper
                try
                {
                    RenderProceduralUnchainedWallpaper(sigPath);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Procedural wallpaper render skipped: {ex.Message}");
                }
            }

            return File.Exists(sigPath) ? sigPath : null;
        }

        public static void RenderProceduralUnchainedWallpaper(string outputPath)
        {
            using (var bmp = new Bitmap(1920, 1080))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                using (var bgBrush = new LinearGradientBrush(
                    new Rectangle(0, 0, 1920, 1080),
                    Color.FromArgb(10, 14, 20),
                    Color.FromArgb(17, 25, 36),
                    LinearGradientMode.ForwardDiagonal))
                {
                    g.FillRectangle(bgBrush, 0, 0, 1920, 1080);
                }

                // Subtle grid lines
                using (var gridPen = new Pen(Color.FromArgb(14, 16, 185, 129), 1f))
                {
                    for (int x = 0; x < 1920; x += 80) g.DrawLine(gridPen, x, 0, x, 1080);
                    for (int y = 0; y < 1080; y += 80) g.DrawLine(gridPen, 0, y, 1920, y);
                }

                // Glowing emerald ring emblem in center
                using (var glowPen = new Pen(Color.FromArgb(45, 16, 185, 129), 18f))
                {
                    g.DrawEllipse(glowPen, 870, 340, 180, 180);
                }
                using (var accentPen = new Pen(Color.FromArgb(230, 16, 215, 130), 5f))
                {
                    g.DrawArc(accentPen, 870, 340, 180, 180, 35, 300);
                }

                using (var titleFont = new Font("Segoe UI", 42f, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 13f, FontStyle.Regular))
                using (var whiteBrush = new SolidBrush(Color.FromArgb(240, 245, 250)))
                using (var emeraldBrush = new SolidBrush(Color.FromArgb(200, 16, 205, 130)))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center };
                    g.DrawString("U", new Font("Segoe UI", 64f, FontStyle.Bold), emeraldBrush, new PointF(960, 368), sf);
                    g.DrawString("GFN UNCHAINED", titleFont, whiteBrush, new PointF(960, 560), sf);
                    g.DrawString("CLOUD DESKTOP & PERSISTENCE ENGINE  •  github.com/Hisokaqq/GFN", subFont, emeraldBrush, new PointF(960, 635), sf);
                }

                bmp.Save(outputPath, ImageFormat.Png);
            }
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

        private static async Task<string> DownloadBingWallpaperAsync(string wallDir)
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
                string target = Path.Combine(wallDir, "bing_today.jpg");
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
