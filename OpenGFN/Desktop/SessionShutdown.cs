using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.AI;
using OpenGFN.Cloud;
using OpenGFN.Core;
using OpenGFN.Persistence;
using OpenGFN.Steam;

namespace OpenGFN.Desktop
{
    /// <summary>
    /// Cleanly terminates a GeForce NOW session.
    /// Standard Windows Shutdown / ExitWindowsEx fails silently on GFN because the kiosk user
    /// lacks SeShutdownPrivilege; ending Steam after flushing persistence triggers GFN's host
    /// agent to flush persistent profile storage (AppData, Documents, Saved Games, I:\) and close the VM.
    /// </summary>
    internal static class SessionShutdown
    {
        public static async Task ExecuteAsync(string baseDirectory, string registryManifestUrl)
        {
            Logger.Info("Shutdown Session requested — flushing persistence and ending GeForce NOW session...");

            try
            {
                LocalAiManager.StopServer(baseDirectory, Settings.Current.LocalAiBridgePort);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Local AI server stop skipped: {ex.Message}");
            }

            try
            {
                GeminiPersistenceManager.BackupPersistedCredentials(baseDirectory, forceLog: true);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Final Antigravity credential flush skipped: {ex.Message}");
            }

            try
            {
                using (var sync = new ShortcutSync(baseDirectory))
                {
                    sync.SyncDesktopNow();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Final shortcut sync skipped: {ex.Message}");
            }

            try
            {
                using (var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                {
                    await Task.WhenAny(
                        AutoPersist.BackupNowAsync(baseDirectory, registryManifestUrl, flushCts.Token),
                        Task.Delay(4000));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Final registry flush error: {ex.Message}");
            }

            if (Settings.Current.GoogleDriveAutoBackupEnabled && GoogleDriveAuth.IsConnected(baseDirectory))
            {
                try
                {
                    Logger.Info("Running final Google Drive backup before session exit...");
                    using (var driveCts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    {
                        await Task.WhenAny(
                            GoogleDriveBackupService.BackupAsync(baseDirectory, force: false, driveCts.Token),
                            Task.Delay(20000));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Final Google Drive backup skipped: {ex.Message}");
                }
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            // Stop 64-bit Steam wrapper first so it cannot respawn steam.exe.
            KillProcessesByName("SalsaSteamStartup");

            // End all steam.exe instances (without /t so we don't kill ourselves mid-command).
            try
            {
                using (Process proc = SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = "/f /im steam.exe",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    proc?.WaitForExit(5000);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"taskkill steam.exe failed ({ex.Message}); falling back to direct process termination.");
            }

            // Belt-and-suspenders fallback in case taskkill was unavailable or missed an instance.
            KillProcessesByName("steam");
        }

        private static void KillProcessesByName(string processName)
        {
            Process[] procs = Process.GetProcessesByName(processName);
            foreach (Process proc in procs)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill();
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
    }
}
