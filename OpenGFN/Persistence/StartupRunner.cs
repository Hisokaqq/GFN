using System;
using System.Diagnostics;
using System.IO;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Persistence
{
    internal static class StartupRunner
    {
        public static string GetBatchPath(string baseDirectory)
        {
            return Path.Combine(baseDirectory, "StartupBatch.bat");
        }

        public static void EnsureBatchExists(string baseDirectory)
        {
            string batchPath = GetBatchPath(baseDirectory);
            if (!File.Exists(batchPath))
            {
                File.WriteAllText(
                    batchPath,
                    "@echo off" + Environment.NewLine +
                    "REM Add commands here to run automatically when OpenGFN starts." + Environment.NewLine);
            }
        }

        public static void RunIfEnabled(string baseDirectory)
        {
            EnsureBatchExists(baseDirectory);

            if (!Settings.Current.RunStartupBatch)
                return;

            string batchPath = GetBatchPath(baseDirectory);
            try
            {
                Logger.Info($"Running startup batch: {batchPath}");
                SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{batchPath}\"",
                    WorkingDirectory = baseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch (Exception ex)
            {
                Logger.Error($"Startup batch failed: {ex.Message}");
            }
        }
    }
}
