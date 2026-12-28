using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenGFN.Core;
using OpenGFN.Installers;

namespace OpenGFN.Steam
{
    /// <summary>
    /// Manages 64-bit Steam (SalsaSteamStartup.exe) installation, PE MZ validation,
    /// desktop shortcut creation, and clean revert to NVIDIA's default 32-bit Steam when disabled.
    /// </summary>
    internal static class SalsaSteamManager
    {
        public const string ExeName = "SalsaSteamStartup.exe";
        public const string InstallerExeName = "SteamSetup.exe";
        private const string PrimaryInstallerUrl = "https://cdn.akamai.steamstatic.com/client/installer/SteamSetup.exe";
        private const string MirrorInstallerUrl = "https://cdn.cloudflare.steamstatic.com/client/installer/SteamSetup.exe";
        private const int MinimumValidPeBytes = 16 * 1024;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

        private static string Steam64Dir
        {
            get
            {
                string preferred = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SalsaSteam");
                if (preferred.IndexOf(' ') < 0)
                    return preferred;

                string gfnFallback = @"I:\Apps\GFNUnchained\SalsaSteam";
                if (Directory.Exists(@"I:\Apps\GFNUnchained"))
                    return gfnFallback;

                return @"C:\Users\Public\SalsaSteam";
            }
        }

        public static bool IsSalsaSteamEntry(AppEntry entry)
        {
            return entry != null &&
                   (string.Equals(entry.ExeName, ExeName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry.ExeName, InstallerExeName, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsValidPeExecutable(string filePath, int minBytes = MinimumValidPeBytes)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length < minBytes)
                    return false;

                byte[] header = new byte[2];
                using (FileStream fs = File.OpenRead(filePath))
                {
                    if (fs.Read(header, 0, 2) != 2)
                        return false;
                }

                return header[0] == (byte)'M' && header[1] == (byte)'Z';
            }
            catch
            {
                return false;
            }
        }

        public static async Task ConfigureAndStartAsync(string baseDirectory, AppEntry entry)
        {
            string exePath = Path.Combine(baseDirectory, ExeName);
            string markerPath = exePath + ".version";

            if (entry != null &&
                string.Equals(entry.ExeName, ExeName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(entry.Url))
            {
                string versionKey = string.IsNullOrWhiteSpace(entry.Version) ? "1.0.0" : entry.Version.Trim();
                bool needsDownload = !File.Exists(exePath) ||
                                     !File.Exists(markerPath) ||
                                     !string.Equals(File.ReadAllText(markerPath).Trim(), versionKey, StringComparison.OrdinalIgnoreCase);

                if (needsDownload)
                {
                    string temp = exePath + ".download";
                    try
                    {
                        using (HttpResponseMessage resp = await Http.GetAsync(entry.Url, HttpCompletionOption.ResponseHeadersRead))
                        {
                            resp.EnsureSuccessStatusCode();
                            using (Stream input = await resp.Content.ReadAsStreamAsync())
                            using (FileStream output = File.Create(temp))
                            {
                                await input.CopyToAsync(output);
                            }
                        }

                        if (IsValidPeExecutable(temp))
                        {
                            if (File.Exists(exePath))
                                File.Delete(exePath);
                            File.Move(temp, exePath);
                            File.WriteAllText(markerPath, versionKey);
                            Logger.Info($"Installed {entry.Name} ({versionKey}).");
                        }
                        else
                        {
                            File.Delete(temp);
                            Logger.Warn("Downloaded SalsaSteamStartup.exe failed PE MZ validation; keeping existing copy.");
                        }
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        Logger.Warn($"SalsaSteam update skipped: {ex.Message}");
                    }
                }
            }

            if (File.Exists(exePath))
            {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string legacyShortcut = Path.Combine(desktopDir, "SalsaSteam 64-bit.lnk");
                try { if (File.Exists(legacyShortcut)) File.Delete(legacyShortcut); } catch { }

                string shortcutName = (entry != null && !string.IsNullOrWhiteSpace(entry.Name))
                    ? entry.Name
                    : "Steam 64-bit";
                string desktopShortcut = Path.Combine(desktopDir, $"{shortcutName}.lnk");
                string currentTarget = NativeMethods.GetShortcutTarget(desktopShortcut);
                if (!File.Exists(desktopShortcut) ||
                    string.IsNullOrWhiteSpace(currentTarget) ||
                    !string.Equals(Path.GetFullPath(currentTarget).TrimEnd('\\'), Path.GetFullPath(exePath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    try { if (File.Exists(desktopShortcut)) File.Delete(desktopShortcut); } catch { }
                    NativeMethods.CreateShortcut(desktopShortcut, exePath, baseDirectory, iconLocation: exePath);
                }
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            if (Settings.Current.Steam64Enabled)
            {
                string targetDir = Steam64Dir;
                string installerUrl = entry?.Url;
                await Task.Run(() =>
                {
                    EnsureSteam64(targetDir, installerUrl);
                    LaunchSteam64(targetDir);
                });
            }
            else
            {
                RevertRegistryToStandardSteam();
            }
        }

        private static bool IsSignedByValve(string filePath)
        {
            try
            {
#pragma warning disable SYSLIB0057
                using (X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath))
#pragma warning restore SYSLIB0057
                {
                    string subject = cert?.Subject ?? string.Empty;
                    return subject.IndexOf("Valve", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureSteam64(string targetDir, string installerUrl = null)
        {
            string preferredDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SalsaSteam");
            if (!string.Equals(targetDir, preferredDir, StringComparison.OrdinalIgnoreCase))
                Logger.Info($"Steam64 target path '{preferredDir}' contains spaces; using space-free fallback '{targetDir}'.");
            else
                Logger.Info($"Steam64 target directory: {targetDir}");

            string steamExe = Path.Combine(targetDir, "steam.exe");
            if (File.Exists(steamExe))
                return;

            string tempInstaller = Path.Combine(Path.GetTempPath(), InstallerExeName);
            try
            {
                Directory.CreateDirectory(targetDir);

                string[] urls = !string.IsNullOrWhiteSpace(installerUrl) &&
                                !string.Equals(installerUrl, PrimaryInstallerUrl, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(installerUrl, MirrorInstallerUrl, StringComparison.OrdinalIgnoreCase)
                    ? new[] { installerUrl, PrimaryInstallerUrl, MirrorInstallerUrl }
                    : new[] { PrimaryInstallerUrl, MirrorInstallerUrl };

                bool downloaded = false;
                Exception lastError = null;
                foreach (string url in urls)
                {
                    try
                    {
                        using (HttpResponseMessage resp = Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                        {
                            resp.EnsureSuccessStatusCode();
                            using (Stream input = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                            using (FileStream output = File.Create(tempInstaller))
                            {
                                input.CopyTo(output);
                            }
                        }

                        if (IsValidPeExecutable(tempInstaller))
                        {
                            downloaded = true;
                            Logger.Info($"Downloaded Steam64 installer from {url}.");
                            break;
                        }

                        Logger.Warn($"Steam64 installer from {url} failed PE MZ validation.");
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        Logger.Warn($"Steam64 installer download failed ({url}): {ex.Message}");
                    }
                }

                if (!downloaded)
                {
                    Logger.Warn($"Steam64 install skipped: could not download valid installer. {lastError?.Message}");
                    return;
                }

                if (!IsSignedByValve(tempInstaller))
                {
                    Logger.Error("Steam64 installer aborted: Authenticode signature is missing or not signed by Valve.");
                    return;
                }

                using (Process proc = Process.Start(new ProcessStartInfo
                {
                    FileName = tempInstaller,
                    Arguments = $"/S /D={targetDir}",
                    WorkingDirectory = targetDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    proc?.WaitForExit();
                }

                bool installed = false;
                for (int i = 0; i < 120; i++)
                {
                    if (File.Exists(steamExe))
                    {
                        installed = true;
                        break;
                    }
                    Thread.Sleep(1000);
                }

                if (installed)
                    Logger.Success($"Installed Steam64 into {targetDir}.");
                else
                    Logger.Error($"Steam64 install failed: {steamExe} did not appear within 120 seconds.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Steam64 download/install failed: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempInstaller)) File.Delete(tempInstaller); } catch { }
            }
        }

        private static void LaunchSteam64(string targetDir)
        {
            string steamExe = Path.Combine(targetDir, "steam.exe");
            if (!File.Exists(steamExe))
            {
                Logger.Warn($"64-bit Steam is enabled, but {steamExe} is not available.");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = steamExe,
                    Arguments = Settings.Current.SteamSilentLaunch ? "-silent" : string.Empty,
                    WorkingDirectory = targetDir,
                    UseShellExecute = true
                });
                Logger.Success($"Started Steam64 from {steamExe}.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Steam64 launch failed: {ex.Message}");
            }
        }

        private static void RevertRegistryToStandardSteam()
        {
            const string defaultSteamExe = @"C:\Program Files (x86)\Steam\steam.exe";
            const string defaultSteamDir = @"C:\Program Files (x86)\Steam";

            if (!File.Exists(defaultSteamExe))
                return;

            try
            {
                using (RegistryKey steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: true))
                {
                    string currentExe = steamKey?.GetValue("SteamExe") as string ?? string.Empty;
                    if (currentExe.IndexOf("SalsaSteam", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        steamKey.SetValue("SteamExe", defaultSteamExe.Replace('\\', '/'), RegistryValueKind.String);
                        steamKey.SetValue("SteamPath", defaultSteamDir.Replace('\\', '/'), RegistryValueKind.String);
                        Logger.Info("Reverted HKCU\\Software\\Valve\\Steam back to standard 32-bit Steam.");
                    }
                }

                using (RegistryKey cmdKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\steam\Shell\Open\Command", writable: true))
                {
                    string currentCmd = cmdKey?.GetValue(string.Empty) as string ?? string.Empty;
                    if (currentCmd.IndexOf("SalsaSteam", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        cmdKey.SetValue(string.Empty, $"\"{defaultSteamExe}\" -- \"%1\"", RegistryValueKind.String);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not revert SalsaSteam registry keys: {ex.Message}");
            }
        }
    }
}
