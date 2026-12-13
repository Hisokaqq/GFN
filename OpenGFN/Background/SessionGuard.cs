using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
#if NETFRAMEWORK
using System.Windows.Forms;
#endif
using OpenGFN.Core;

namespace OpenGFN.Background
{
    /// <summary>
    /// Background session protection watchers:
    /// 1. EAC Blocker: terminates kernel Easy Anti-Cheat processes before they shut down the GFN VM.
    /// 2. Brick Prevention: watches Steam localconfig.vdf for "LaunchOptions" which can brick GFN launches.
    /// </summary>
    internal static class SessionGuard
    {
        private static readonly string[] EacProcessNames =
        {
            "EasyAntiCheat_EOS_Setup",
            "EasyAntiCheat_Setup",
            "EasyAntiCheat",
            "EasyAntiCheat_EOS"
        };

        public const string BlacklistedVdfToken = "\"LaunchOptions\"";

        public static async Task RunEacBlockerAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(5000, token);
                    bool terminatedAny = false;

                    foreach (string name in EacProcessNames)
                    {
                        Process[] procs = Process.GetProcessesByName(name);
                        foreach (Process proc in procs)
                        {
                            try
                            {
                                if (!proc.HasExited)
                                {
                                    proc.Kill();
                                    Logger.Warn($"Terminated unsupported anti-cheat process: {proc.ProcessName}");
                                    terminatedAny = true;
                                }
                            }
                            catch { }
                            finally
                            {
                                proc.Dispose();
                            }
                        }
                    }

                    if (terminatedAny)
                    {
#if NETFRAMEWORK
                        _ = Task.Run(() => MessageBox.Show(
                            "Easy Anti-Cheat processes were terminated to prevent GeForce NOW session shutdown. Kernel anti-cheat games cannot run without administrator privileges.",
                            "OpenGFN Session Guard",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information));
#endif
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public static bool ContainsBlacklistedLaunchOptions(string vdfContent)
        {
            return !string.IsNullOrEmpty(vdfContent) &&
                   vdfContent.IndexOf(BlacklistedVdfToken, StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// Checks a localconfig.vdf file for "LaunchOptions" and removes the file if detected.
        /// Returns true if a bricking config was detected and deleted.
        /// </summary>
        public static bool InspectAndCleanVdfFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return false;

            string content = File.ReadAllText(filePath);
            if (!ContainsBlacklistedLaunchOptions(content))
                return false;

            File.Delete(filePath);
            Logger.Error($"Removed bricking Steam LaunchOptions config: {filePath}");
            return true;
        }

        public static async Task RunBrickPreventionAsync(CancellationToken token, string steamUserDataDir = @"C:\Program Files (x86)\Steam\userdata")
        {
            if (!Directory.Exists(steamUserDataDir))
                return;

            // Initial scan of existing localconfig.vdf files
            try
            {
                foreach (string vdf in Directory.GetFiles(steamUserDataDir, "localconfig.vdf", SearchOption.AllDirectories))
                {
                    HandleTriggeredVdf(vdf);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Initial VDF scan warning: {ex.Message}");
            }

            try
            {
                using (var watcher = new FileSystemWatcher(steamUserDataDir, "localconfig.vdf")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                    EnableRaisingEvents = true
                })
                {
                    FileSystemEventHandler onWrite = (s, e) => HandleTriggeredVdf(e.FullPath);
                    RenamedEventHandler onRename = (s, e) => HandleTriggeredVdf(e.FullPath);

                    watcher.Created += onWrite;
                    watcher.Changed += onWrite;
                    watcher.Renamed += onRename;

                    await Task.Delay(Timeout.Infinite, token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($"Brick prevention watcher stopped: {ex.Message}");
            }
        }

        private static void HandleTriggeredVdf(string path)
        {
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        if (InspectAndCleanVdfFile(path))
                        {
                            IntPtr console = NativeMethods.GetConsoleWindow();
                            if (console != IntPtr.Zero)
                                NativeMethods.ShowWindow(console, NativeMethods.SW_SHOW);

                            Logger.Error("STEAM LAUNCH OPTIONS DETECTED! Removed localconfig.vdf and stopping Steam to prevent session bricking.");
                            foreach (Process p in Process.GetProcessesByName("steam"))
                            {
                                try { p.Kill(); } catch { }
                                finally { p.Dispose(); }
                            }
                        }
                        return;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(200);
                    }
                    catch
                    {
                        return;
                    }
                }
            });
        }
    }
}
