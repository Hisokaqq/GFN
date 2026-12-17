using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace OpenGFN.Core
{
    internal sealed class BootTimingEntry
    {
        public string Name { get; set; }
        public string Category { get; set; }
        public TimeSpan Duration { get; set; }
        public long BytesDownloaded { get; set; }
        public string Note { get; set; }
    }

    /// <summary>
    /// Tracks boot stage durations, individual app/package download times and byte sizes,
    /// and workspace/drive GB usage, then prints and persists a structured summary to the
    /// console and gfn-unchained.log.
    /// </summary>
    internal static class BootProfiler
    {
        private static readonly object SyncLock = new object();
        private static readonly Stopwatch BootWatch = new Stopwatch();
        private static readonly List<BootTimingEntry> Entries = new List<BootTimingEntry>();

        public static void Reset()
        {
            lock (SyncLock)
            {
                Entries.Clear();
                BootWatch.Restart();
            }
        }

        public static TimeSpan TotalElapsed
        {
            get
            {
                lock (SyncLock)
                {
                    return BootWatch.Elapsed;
                }
            }
        }

        public static void RecordStage(string name, TimeSpan duration, long bytesDownloaded = 0, string note = null)
        {
            Record("Stage", name, duration, bytesDownloaded, note);
        }

        public static void RecordItem(string name, TimeSpan duration, long bytesDownloaded = 0, string note = null)
        {
            Record("Item", name, duration, bytesDownloaded, note);
        }

        private static void Record(string category, string name, TimeSpan duration, long bytesDownloaded, string note)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            lock (SyncLock)
            {
                Entries.Add(new BootTimingEntry
                {
                    Category = category,
                    Name = name,
                    Duration = duration,
                    BytesDownloaded = Math.Max(0L, bytesDownloaded),
                    Note = note ?? string.Empty
                });
            }
        }

        public static async Task TimeStageAsync(string stageName, Func<Task> action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await action();
            }
            finally
            {
                sw.Stop();
                RecordStage(stageName, sw.Elapsed);
            }
        }

        public static async Task<T> TimeStageAsync<T>(string stageName, Func<Task<T>> action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                return await action();
            }
            finally
            {
                sw.Stop();
                RecordStage(stageName, sw.Elapsed);
            }
        }

        public static void TimeStage(string stageName, Action action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                action();
            }
            finally
            {
                sw.Stop();
                RecordStage(stageName, sw.Elapsed);
            }
        }

        public static BootTimingEntry GetSlowestStage()
        {
            lock (SyncLock)
            {
                return Entries
                    .Where(e => e.Category == "Stage")
                    .OrderByDescending(e => e.Duration)
                    .FirstOrDefault();
            }
        }

        public static BootTimingEntry GetSlowestItem()
        {
            lock (SyncLock)
            {
                return Entries
                    .Where(e => e.Category == "Item")
                    .OrderByDescending(e => e.Duration)
                    .FirstOrDefault();
            }
        }

        public static long GetTotalDownloadedBytes()
        {
            lock (SyncLock)
            {
                long total = 0;
                foreach (BootTimingEntry entry in Entries)
                    total += entry.BytesDownloaded;
                return total;
            }
        }

        public static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalSeconds >= 1.0)
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} s", duration.TotalSeconds);

            return string.Format(CultureInfo.InvariantCulture, "{0} ms", Math.Max(0, (long)Math.Round(duration.TotalMilliseconds)));
        }

        public static string FormatSizeWithGb(long bytes)
        {
            const double bytesPerMb = 1024.0 * 1024.0;
            const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;

            if (bytes <= 0)
                return "0.00 GB";

            double gb = bytes / bytesPerGb;
            if (bytes >= (long)bytesPerGb)
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB", gb);

            double mb = bytes / bytesPerMb;
            return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB ({1:F3} GB)", mb, gb);
        }

        public static long CalculateDirectorySizeBytes(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return 0;

            long total = 0;
            var stack = new Stack<string>();
            stack.Push(directoryPath);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                try
                {
                    foreach (string file in Directory.GetFiles(current))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch { }
                    }

                    foreach (string subDir in Directory.GetDirectories(current))
                    {
                        try
                        {
                            FileAttributes attrs = File.GetAttributes(subDir);
                            if ((attrs & FileAttributes.ReparsePoint) != 0)
                                continue;
                            stack.Push(subDir);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return total;
        }

        public static List<string> BuildSummaryLines(string baseDirectory, TimeSpan? totalElapsedOverride = null)
        {
            List<BootTimingEntry> stages;
            List<BootTimingEntry> items;
            TimeSpan totalElapsed;

            lock (SyncLock)
            {
                stages = Entries
                    .Where(e => e.Category == "Stage")
                    .OrderByDescending(e => e.Duration)
                    .ToList();
                items = Entries
                    .Where(e => e.Category == "Item")
                    .OrderByDescending(e => e.Duration)
                    .ToList();
                totalElapsed = totalElapsedOverride ?? BootWatch.Elapsed;
            }

            long totalDownloaded = items.Sum(i => i.BytesDownloaded) + stages.Sum(s => s.BytesDownloaded);
            BootTimingEntry slowestStage = stages.FirstOrDefault();
            BootTimingEntry slowestItem = items.FirstOrDefault();

            var lines = new List<string>
            {
                "================ BOOT PERFORMANCE & STORAGE SUMMARY ================",
                $"Total Boot Time : {FormatDuration(totalElapsed)}  |  Downloaded This Boot: {FormatSizeWithGb(totalDownloaded)}"
            };

            if (slowestStage != null)
            {
                lines.Add($"Slowest Stage   : {slowestStage.Name} ({FormatDuration(slowestStage.Duration)})");
            }

            if (slowestItem != null)
            {
                string itemSize = slowestItem.BytesDownloaded > 0
                    ? FormatSizeWithGb(slowestItem.BytesDownloaded)
                    : (string.IsNullOrEmpty(slowestItem.Note) ? "cached" : slowestItem.Note);
                lines.Add($"Slowest Item    : {slowestItem.Name} ({FormatDuration(slowestItem.Duration)}, {itemSize})");
            }

            if (stages.Count > 0)
            {
                lines.Add("--- Top Boot Stages (slowest first) ---");
                foreach (BootTimingEntry stage in stages.Take(6))
                {
                    string extra = stage.BytesDownloaded > 0 ? $" | {FormatSizeWithGb(stage.BytesDownloaded)}" : string.Empty;
                    lines.Add($"  • {stage.Name,-34} {FormatDuration(stage.Duration),9}{extra}");
                }
            }

            if (items.Count > 0)
            {
                lines.Add("--- Top 5 Slowest Apps / Packages ---");
                foreach (BootTimingEntry item in items.Take(5))
                {
                    string sizeText = item.BytesDownloaded > 0
                        ? FormatSizeWithGb(item.BytesDownloaded)
                        : (string.IsNullOrEmpty(item.Note) ? "cached" : item.Note);
                    lines.Add($"  • {item.Name,-34} {FormatDuration(item.Duration),9}  [{sizeText}]");
                }
            }

            // Storage & GB usage breakdown
            lines.Add("--- Storage Usage (GB) ---");
            try
            {
                string root = !string.IsNullOrWhiteSpace(baseDirectory) ? Path.GetPathRoot(baseDirectory) : null;
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        double totalGb = di.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        double freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        double usedGb = totalGb - freeGb;
                        lines.Add(string.Format(
                            CultureInfo.InvariantCulture,
                            "  • Drive {0,-28} Used: {1:F2} GB / {2:F2} GB  (Free: {3:F2} GB)",
                            di.Name.TrimEnd('\\'),
                            usedGb,
                            totalGb,
                            freeGb));
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(baseDirectory) && Directory.Exists(baseDirectory))
            {
                long workspaceBytes = CalculateDirectorySizeBytes(baseDirectory);
                lines.Add($"  • Workspace Total                  {FormatSizeWithGb(workspaceBytes)}");

                string[] folders = { "PortableApps", "SilentApps", "WinXShell", "Zxplorer", "Game Saves", "RegistryBackups" };
                foreach (string folder in folders)
                {
                    string full = Path.Combine(baseDirectory, folder);
                    if (!Directory.Exists(full))
                        continue;

                    long bytes = CalculateDirectorySizeBytes(full);
                    lines.Add($"      - {folder,-26} {FormatSizeWithGb(bytes)}");
                }
            }

            if (!string.IsNullOrEmpty(Logger.LogFilePath))
            {
                lines.Add($"Saved Log File  : {Logger.LogFilePath}");
            }
            lines.Add("====================================================================");
            return lines;
        }

        public static void LogSummary(string baseDirectory)
        {
            List<string> lines = BuildSummaryLines(baseDirectory);
            foreach (string line in lines)
            {
                if (line.StartsWith("Slowest Stage", StringComparison.Ordinal) ||
                    line.StartsWith("Slowest Item", StringComparison.Ordinal))
                {
                    Logger.Warn(line);
                }
                else if (line.StartsWith("====", StringComparison.Ordinal) ||
                         line.StartsWith("Total Boot Time", StringComparison.Ordinal))
                {
                    Logger.Success(line);
                }
                else
                {
                    Logger.Info(line);
                }
            }
        }
    }
}
