using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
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
        private const int MinimumValidPeBytes = 16 * 1024;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };

        public static bool IsSalsaSteamEntry(AppEntry entry)
        {
            return entry != null &&
                   string.Equals(entry.ExeName, ExeName, StringComparison.OrdinalIgnoreCase);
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

            if (entry != null && !string.IsNullOrWhiteSpace(entry.Url))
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
                if (!File.Exists(exePath))
                {
                    Logger.Warn("64-bit Steam is enabled, but SalsaSteamStartup.exe is not available.");
                    return;
                }

                Process[] running = Process.GetProcessesByName("SalsaSteamStartup");
                bool alreadyRunning = running.Length > 0;
                foreach (Process p in running) p.Dispose();

                if (!alreadyRunning)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = Settings.Current.SteamSilentLaunch ? "true" : "false",
                        WorkingDirectory = baseDirectory,
                        UseShellExecute = true
                    });
                    Logger.Success("Started 64-bit Steam (SalsaSteam).");
                }
            }
            else
            {
                RevertRegistryToStandardSteam();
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
