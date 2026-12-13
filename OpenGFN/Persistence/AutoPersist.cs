using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Installers;
using OpenGFN.Steam;

namespace OpenGFN.Persistence
{
    internal static class AutoPersist
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        public static void ApplyCustomRegistryFiles(string baseDirectory)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string customRegDir = Path.Combine(baseDirectory, "CustomRegistry");
            Directory.CreateDirectory(customRegDir);

            foreach (string regFile in Directory.GetFiles(customRegDir, "*.reg"))
            {
                try
                {
                    Logger.Info($"Importing custom registry file: {Path.GetFileName(regFile)}");
                    RunRegExe($"import \"{regFile}\"");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Custom registry import failed ({regFile}): {ex.Message}");
                }
            }
        }

        public static async Task RunRegistrySyncAsync(
            CancellationToken token,
            string baseDirectory,
            string registryManifestUrl,
            int fallbackIntervalSeconds,
            TaskCompletionSource<bool> initialRestoreSignal = null)
        {
            string backupDir = Path.Combine(baseDirectory, "RegistryBackups");
            Directory.CreateDirectory(backupDir);

            List<RegistryEntry> entries;
            int intervalSeconds;
            var restoreWatch = Stopwatch.StartNew();
            try
            {
                (entries, intervalSeconds) = await LoadConfigAsync(registryManifestUrl, fallbackIntervalSeconds);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // 1. Restore existing backups once on startup.
                    foreach (RegistryEntry entry in entries)
                    {
                        string file = Path.Combine(backupDir, entry.File);
                        if (!File.Exists(file))
                            continue;

                        try
                        {
                            Logger.Info($"Restoring registry key: {entry.Key}");
                            RunRegExe($"import \"{file}\"");
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"Registry restore failed for {entry.Key}: {ex.Message}");
                        }
                    }

                    ApplyCustomRegistryFiles(baseDirectory);
                    Logger.Success($"Initial registry restore complete ({BootProfiler.FormatDuration(restoreWatch.Elapsed)}).");
                }
            }
            finally
            {
                restoreWatch.Stop();
                BootProfiler.RecordStage("Initial Registry Restore", restoreWatch.Elapsed);
                initialRestoreSignal?.TrySetResult(true);
            }

            // 2. Periodic backup loop.
            int delayMs = Math.Max(5, intervalSeconds) * 1000;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(delayMs, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    continue;

                ExportEntries(entries, backupDir, token);
            }
        }

        public static async Task BackupNowAsync(string baseDirectory, string registryManifestUrl, CancellationToken token = default)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                string backupDir = Path.Combine(baseDirectory, "RegistryBackups");
                Directory.CreateDirectory(backupDir);
                (List<RegistryEntry> entries, _) = await LoadConfigAsync(registryManifestUrl, 5);
                ExportEntries(entries, backupDir, token);
                Logger.Info("Flushed registry backups prior to session shutdown.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Final registry flush skipped: {ex.Message}");
            }
        }

        private static void ExportEntries(List<RegistryEntry> entries, string backupDir, CancellationToken token)
        {
            foreach (RegistryEntry entry in entries)
            {
                if (token.IsCancellationRequested)
                    break;

                try
                {
                    string file = Path.Combine(backupDir, entry.File);
                    RunRegExe($"export \"{entry.Key}\" \"{file}\" /y");
                }
                catch
                {
                    // Ignore missing keys during export.
                }
            }
        }

        private static async Task<(List<RegistryEntry>, int)> LoadConfigAsync(string manifestUrl, int fallbackInterval)
        {
            if (!DefaultManifests.IsUnconfiguredPlaceholderUrl(manifestUrl))
            {
                try
                {
                    string json = await Http.GetStringAsync(manifestUrl);
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(RegistryBackupConfig));
                        var config = (RegistryBackupConfig)serializer.ReadObject(ms);
                        if (config?.RegistryKeys != null && config.RegistryKeys.Count > 0)
                        {
                            int interval = config.BackupIntervalSeconds > 0 ? config.BackupIntervalSeconds : fallbackInterval;
                            return (config.RegistryKeys, interval);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Using built-in registry list ({ex.Message}).");
                }
            }

            return (DefaultManifests.GetDefaultRegistryEntries(), fallbackInterval);
        }

        private static void RunRegExe(string arguments)
        {
            using (Process proc = SteamDetach.StartClean(new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = arguments,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            }))
            {
                proc?.WaitForExit(5000);
            }
        }
    }
}
