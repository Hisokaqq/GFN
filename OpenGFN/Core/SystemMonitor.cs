using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace OpenGFN.Core
{
    internal sealed class ProcessResourceInfo
    {
        public int Pid { get; set; }
        public string Name { get; set; } = string.Empty;
        public int InstanceCount { get; set; } = 1;
        public double CpuPercent { get; set; }
        public long MemoryBytes { get; set; }

        public string DisplayName => InstanceCount > 1 ? $"{Name} ({InstanceCount})" : Name;
    }

    internal sealed class GpuMetrics
    {
        public string Name { get; set; } = "Unknown GPU";
        public bool HasUsage { get; set; }
        public double UsagePercent { get; set; }
        public ulong VramUsedBytes { get; set; }
        public ulong VramTotalBytes { get; set; }
        public string Source { get; set; } = "Unavailable";

        public double VramUsagePercent => VramTotalBytes > 0
            ? SystemMonitor.ClampPercent(100.0 * VramUsedBytes / VramTotalBytes)
            : 0.0;
    }

    internal sealed class SystemSpecsSnapshot
    {
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;

        public string CpuName { get; set; } = "Unknown CPU";
        public int PhysicalCores { get; set; }
        public int LogicalThreads { get; set; }
        public double CpuUsagePercent { get; set; }

        public GpuMetrics Gpu { get; set; } = new GpuMetrics();

        public ulong RamUsedBytes { get; set; }
        public ulong RamTotalBytes { get; set; }
        public double RamUsagePercent { get; set; }

        public string OsDescription { get; set; } = string.Empty;
        public string WorkspaceDriveSummary { get; set; } = string.Empty;
        public List<ProcessResourceInfo> TopProcesses { get; set; } = new List<ProcessResourceInfo>();
    }

    /// <summary>
    /// Zero-NuGet, non-admin-safe live hardware and resource monitor for GeForce NOW Windows VMs.
    /// Uses Win32 P/Invoke (GetSystemTimes, GlobalMemoryStatusEx, GetLogicalProcessorInformationEx),
    /// native NVML (nvml.dll) with nvidia-smi.exe + Registry fallbacks, and Process deltas for top processes.
    /// </summary>
    internal sealed class SystemMonitor : IDisposable
    {
        private const int RelationProcessorCore = 0;
        private const int ErrorInsufficientBuffer = 122;
        private const int MaxNvidiaSmiConsecutiveFailures = 2;

        private readonly object _syncLock = new object();
        private bool _disposed;

        // Cached static hardware info
        private bool _staticInfoLoaded;
        private string _cpuName = "Unknown CPU";
        private int _physicalCores;
        private int _logicalThreads;
        private string _osDescription = string.Empty;
        private string _fallbackGpuName = "Unknown GPU";
        private ulong _fallbackVramTotalBytes;

        // CPU delta tracking
        private bool _hasPrevCpuTimes;
        private ulong _prevIdleTime;
        private ulong _prevKernelTime;
        private ulong _prevUserTime;

        // Process CPU delta tracking
        private readonly Stopwatch _processClock = Stopwatch.StartNew();
        private double _prevProcessSampleMs = -1;
        private Dictionary<int, ProcessCpuSample> _prevProcessCpu = new Dictionary<int, ProcessCpuSample>();

        // GPU providers
        private NvmlSession _nvml;
        private bool _nvmlAttempted;
        private string _nvidiaSmiPath;
        private bool _nvidiaSmiSearched;
        private int _nvidiaSmiFailureCount;

        private struct ProcessCpuSample
        {
            public string Name;
            public double TotalProcessorMs;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;

            public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformationEx(
            int relationshipType,
            IntPtr buffer,
            ref uint returnedLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        /// <summary>
        /// Primes CPU and per-process baselines so the very first UI refresh displays live CPU percentages.
        /// </summary>
        public void PrimeBaselines()
        {
            lock (_syncLock)
            {
                if (_disposed)
                    return;

                EnsureStaticInfoLoaded();
                SampleCpuUsagePercent();
                SampleTopProcesses(maxCount: 5);
            }
        }

        public SystemSpecsSnapshot CaptureSnapshot(string baseDirectory = null, int maxProcesses = 5)
        {
            lock (_syncLock)
            {
                if (_disposed)
                    return new SystemSpecsSnapshot();

                EnsureStaticInfoLoaded();

                var snapshot = new SystemSpecsSnapshot
                {
                    CapturedAtUtc = DateTime.UtcNow,
                    CpuName = _cpuName,
                    PhysicalCores = _physicalCores,
                    LogicalThreads = _logicalThreads,
                    CpuUsagePercent = SampleCpuUsagePercent(),
                    Gpu = SampleGpu(),
                    OsDescription = _osDescription,
                    WorkspaceDriveSummary = ReadDriveSummary(baseDirectory),
                    TopProcesses = SampleTopProcesses(maxProcesses)
                };

                SampleMemory(out ulong ramUsed, out ulong ramTotal, out double ramPct);
                snapshot.RamUsedBytes = ramUsed;
                snapshot.RamTotalBytes = ramTotal;
                snapshot.RamUsagePercent = ramPct;

                return snapshot;
            }
        }

        public void Dispose()
        {
            lock (_syncLock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                try
                {
                    _nvml?.Dispose();
                }
                catch
                {
                }
                _nvml = null;
                _prevProcessCpu.Clear();
            }
        }

        private void EnsureStaticInfoLoaded()
        {
            if (_staticInfoLoaded)
                return;

            _staticInfoLoaded = true;
            _logicalThreads = Math.Max(1, Environment.ProcessorCount);
            _physicalCores = ReadPhysicalCoreCount(_logicalThreads);
            _cpuName = ReadCpuName();
            _osDescription = ReadOsDescription();
            ReadFallbackGpuFromRegistry(out _fallbackGpuName, out _fallbackVramTotalBytes);
        }

        private double SampleCpuUsagePercent()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return 0.0;

            try
            {
                if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
                    return 0.0;

                ulong idle = idleFt.ToUInt64();
                ulong kernel = kernelFt.ToUInt64();
                ulong user = userFt.ToUInt64();

                if (!_hasPrevCpuTimes)
                {
                    _prevIdleTime = idle;
                    _prevKernelTime = kernel;
                    _prevUserTime = user;
                    _hasPrevCpuTimes = true;
                    return 0.0;
                }

                double pct = CalculateCpuUsagePercent(_prevIdleTime, _prevKernelTime, _prevUserTime, idle, kernel, user);
                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;
                return pct;
            }
            catch
            {
                return 0.0;
            }
        }

        private static void SampleMemory(out ulong usedBytes, out ulong totalBytes, out double usagePercent)
        {
            usedBytes = 0;
            totalBytes = 0;
            usagePercent = 0.0;

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                var status = new MEMORYSTATUSEX
                {
                    dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX))
                };
                if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
                    return;

                totalBytes = status.ullTotalPhys;
                usedBytes = status.ullTotalPhys > status.ullAvailPhys
                    ? status.ullTotalPhys - status.ullAvailPhys
                    : 0UL;
                usagePercent = ClampPercent(100.0 * usedBytes / totalBytes);
            }
            catch
            {
            }
        }

        private GpuMetrics SampleGpu()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Tier 1: Direct native NVML (nvml.dll) — zero process spawning overhead
                if (!_nvmlAttempted)
                {
                    _nvmlAttempted = true;
                    _nvml = NvmlSession.TryCreate();
                }

                if (_nvml != null && _nvml.TryQuery(out GpuMetrics nvmlMetrics))
                {
                    if (string.IsNullOrWhiteSpace(nvmlMetrics.Name) || nvmlMetrics.Name == "Unknown GPU")
                        nvmlMetrics.Name = _fallbackGpuName;
                    if (nvmlMetrics.VramTotalBytes == 0 && _fallbackVramTotalBytes > 0)
                        nvmlMetrics.VramTotalBytes = _fallbackVramTotalBytes;
                    return nvmlMetrics;
                }

                // Tier 2: nvidia-smi.exe fallback
                if (_nvidiaSmiFailureCount < MaxNvidiaSmiConsecutiveFailures)
                {
                    if (TryQueryNvidiaSmi(out GpuMetrics smiMetrics))
                    {
                        _nvidiaSmiFailureCount = 0;
                        if (string.IsNullOrWhiteSpace(smiMetrics.Name) || smiMetrics.Name == "Unknown GPU")
                            smiMetrics.Name = _fallbackGpuName;
                        if (smiMetrics.VramTotalBytes == 0 && _fallbackVramTotalBytes > 0)
                            smiMetrics.VramTotalBytes = _fallbackVramTotalBytes;
                        return smiMetrics;
                    }

                    _nvidiaSmiFailureCount++;
                }
            }

            // Tier 3: Registry display adapter fallback
            return new GpuMetrics
            {
                Name = _fallbackGpuName,
                HasUsage = false,
                UsagePercent = 0.0,
                VramUsedBytes = 0,
                VramTotalBytes = _fallbackVramTotalBytes,
                Source = _fallbackGpuName != "Unknown GPU" ? "Registry" : "Unavailable"
            };
        }

        private bool TryQueryNvidiaSmi(out GpuMetrics metrics)
        {
            metrics = null;

            if (!_nvidiaSmiSearched)
            {
                _nvidiaSmiSearched = true;
                _nvidiaSmiPath = FindNvidiaSmiPath();
            }

            if (string.IsNullOrEmpty(_nvidiaSmiPath))
                return false;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _nvidiaSmiPath,
                    Arguments = "--query-gpu=name,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                        return false;

                    proc.ErrorDataReceived += (s, e) => { };
                    proc.BeginErrorReadLine();
                    var readTask = proc.StandardOutput.ReadToEndAsync();

                    if (!proc.WaitForExit(1500))
                    {
                        try { proc.Kill(); } catch { }
                        return false;
                    }

                    if (!readTask.Wait(500) || proc.ExitCode != 0)
                        return false;

                    return TryParseNvidiaSmiCsv(readTask.Result, out metrics);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string FindNvidiaSmiPath()
        {
            string[] candidates =
            {
                Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
            };

            foreach (string path in candidates)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
            }

            // Check PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathEnv.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    string candidate = Path.Combine(dir.Trim(), "nvidia-smi.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                }
            }

            return null;
        }

        private List<ProcessResourceInfo> SampleTopProcesses(int maxCount)
        {
            double nowMs = _processClock.Elapsed.TotalMilliseconds;
            double elapsedMs = _prevProcessSampleMs >= 0 ? (nowMs - _prevProcessSampleMs) : 0.0;
            bool hasBaseline = elapsedMs >= 50.0;
            int logicalCores = Math.Max(1, _logicalThreads > 0 ? _logicalThreads : Environment.ProcessorCount);

            var nextMap = new Dictionary<int, ProcessCpuSample>();
            var rawList = new List<ProcessResourceInfo>();

            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch
            {
                return rawList;
            }

            foreach (Process proc in processes)
            {
                try
                {
                    int pid = proc.Id;
                    if (pid <= 0)
                        continue;

                    string name = proc.ProcessName;
                    if (string.IsNullOrWhiteSpace(name) ||
                        string.Equals(name, "Idle", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, "System Idle Process", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    long memBytes = 0;
                    try { memBytes = Math.Max(0L, proc.WorkingSet64); } catch { }

                    double cpuPct = 0.0;
                    try
                    {
                        double totalCpuMs = proc.TotalProcessorTime.TotalMilliseconds;
                        nextMap[pid] = new ProcessCpuSample
                        {
                            Name = name,
                            TotalProcessorMs = totalCpuMs
                        };

                        if (hasBaseline &&
                            _prevProcessCpu.TryGetValue(pid, out ProcessCpuSample prev) &&
                            string.Equals(prev.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            double deltaCpuMs = totalCpuMs - prev.TotalProcessorMs;
                            if (deltaCpuMs > 0)
                            {
                                cpuPct = ClampPercent((deltaCpuMs / (elapsedMs * logicalCores)) * 100.0);
                            }
                        }
                    }
                    catch
                    {
                        // Standard non-admin users cannot read TotalProcessorTime for SYSTEM/protected processes;
                        // we still include their WorkingSet64 memory safely.
                    }

                    rawList.Add(new ProcessResourceInfo
                    {
                        Pid = pid,
                        Name = name,
                        InstanceCount = 1,
                        CpuPercent = cpuPct,
                        MemoryBytes = memBytes
                    });
                }
                catch
                {
                }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }

            _prevProcessCpu = nextMap;
            _prevProcessSampleMs = nowMs;

            return AggregateAndSelectTopProcesses(rawList, maxCount);
        }

        private static string ReadCpuName()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                    {
                        string raw = key?.GetValue("ProcessorNameString") as string;
                        if (!string.IsNullOrWhiteSpace(raw))
                            return NormalizeWhitespace(raw);
                    }
                }
                catch
                {
                }
            }

            string envId = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
            return !string.IsNullOrWhiteSpace(envId) ? NormalizeWhitespace(envId) : "Unknown CPU";
        }

        private static int ReadPhysicalCoreCount(int fallbackLogical)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return fallbackLogical;

            try
            {
                uint length = 0;
                GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref length);
                if (length == 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                    return fallbackLogical;

                IntPtr buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref length))
                        return fallbackLogical;

                    int cores = 0;
                    int offset = 0;
                    int totalBytes = (int)length;
                    while (offset + 8 <= totalBytes)
                    {
                        int relationship = Marshal.ReadInt32(buffer, offset);
                        int size = Marshal.ReadInt32(buffer, offset + 4);
                        if (size < 8 || offset + size > totalBytes)
                            break;

                        if (relationship == RelationProcessorCore)
                            cores++;

                        offset += size;
                    }

                    return (cores > 0 && cores <= fallbackLogical) ? cores : fallbackLogical;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return fallbackLogical;
            }
        }

        private static string ReadOsDescription()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    {
                        if (key != null)
                        {
                            string product = key.GetValue("ProductName") as string ?? "Windows";
                            string displayVer = key.GetValue("DisplayVersion") as string ?? string.Empty;
                            string buildStr = key.GetValue("CurrentBuildNumber") as string ?? string.Empty;

                            if (int.TryParse(buildStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int build) &&
                                build >= 22000 &&
                                product.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
                            {
                                product = "Windows 11" + product.Substring("Windows 10".Length);
                            }

                            var parts = new List<string>();
                            if (!string.IsNullOrWhiteSpace(displayVer))
                                parts.Add(displayVer.Trim());
                            if (!string.IsNullOrWhiteSpace(buildStr))
                                parts.Add("Build " + buildStr.Trim());

                            return parts.Count > 0 ? $"{product.Trim()} ({string.Join(", ", parts)})" : product.Trim();
                        }
                    }
                }
                catch
                {
                }
            }

            return RuntimeInformation.OSDescription;
        }

        private static void ReadFallbackGpuFromRegistry(out string gpuName, out ulong vramTotalBytes)
        {
            gpuName = "Unknown GPU";
            vramTotalBytes = 0;

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                using (RegistryKey classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (classKey == null)
                        return;

                    int bestScore = -1;
                    foreach (string subName in classKey.GetSubKeyNames())
                    {
                        if (subName.Length != 4 || !subName.All(char.IsDigit))
                            continue;

                        try
                        {
                            using (RegistryKey adapter = classKey.OpenSubKey(subName))
                            {
                                if (adapter == null)
                                    continue;

                                string desc = adapter.GetValue("DriverDesc") as string;
                                if (string.IsNullOrWhiteSpace(desc))
                                    desc = DecodeRegistryStringValue(adapter.GetValue("HardwareInformation.AdapterString"));
                                if (string.IsNullOrWhiteSpace(desc))
                                    continue;

                                desc = NormalizeWhitespace(desc);
                                ulong mem = ReadRegistryMemoryBytes(adapter.GetValue("HardwareInformation.qwMemorySize"));
                                if (mem == 0)
                                    mem = ReadRegistryMemoryBytes(adapter.GetValue("HardwareInformation.MemorySize"));

                                int score = ScoreGpuName(desc, mem);
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    gpuName = desc;
                                    vramTotalBytes = mem;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static int ScoreGpuName(string name, ulong vramBytes)
        {
            int score = vramBytes > 0 ? 10 : 0;
            if (name.IndexOf("Microsoft Basic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Indirect Display", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Virtual Display", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 0;
            }

            if (name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                score += 100;
            }
            else if (name.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     name.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                score += 50;
            }

            return score;
        }

        private static string DecodeRegistryStringValue(object value)
        {
            if (value is string s)
                return s;
            if (value is byte[] bytes && bytes.Length >= 2)
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            return null;
        }

        private static ulong ReadRegistryMemoryBytes(object value)
        {
            if (value == null)
                return 0;
            if (value is long l && l > 0)
                return (ulong)l;
            if (value is ulong ul)
                return ul;
            if (value is int i && i > 0)
                return (uint)i;
            if (value is uint ui)
                return ui;
            if (value is byte[] bytes)
            {
                if (bytes.Length >= 8)
                    return BitConverter.ToUInt64(bytes, 0);
                if (bytes.Length >= 4)
                    return BitConverter.ToUInt32(bytes, 0);
            }
            return 0;
        }

        private static string ReadDriveSummary(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return string.Empty;

            try
            {
                string root = Path.GetPathRoot(baseDirectory);
                if (string.IsNullOrEmpty(root))
                    return string.Empty;

                var di = new DriveInfo(root);
                if (!di.IsReady)
                    return string.Empty;

                double freeGb = BytesToGiB(di.AvailableFreeSpace);
                double totalGb = BytesToGiB(di.TotalSize);
                string label = di.Name.TrimEnd('\\');
                return $"Drive {label} {freeGb.ToString("F1", CultureInfo.InvariantCulture)} GB free / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GB";
            }
            catch
            {
                return string.Empty;
            }
        }

        // ---------- Pure, Unit-Testable Helpers ----------

        public static double CalculateCpuUsagePercent(
            ulong prevIdle,
            ulong prevKernel,
            ulong prevUser,
            ulong currIdle,
            ulong currKernel,
            ulong currUser)
        {
            if (currIdle < prevIdle || currKernel < prevKernel || currUser < prevUser)
                return 0.0;

            ulong dIdle = currIdle - prevIdle;
            ulong dKernel = currKernel - prevKernel;
            ulong dUser = currUser - prevUser;
            ulong dTotal = dKernel + dUser;
            if (dTotal == 0)
                return 0.0;

            ulong dBusy = dTotal > dIdle ? (dTotal - dIdle) : 0UL;
            return ClampPercent(100.0 * dBusy / dTotal);
        }

        public static bool TryParseNvidiaSmiCsv(string stdout, out GpuMetrics best)
        {
            best = null;
            if (string.IsNullOrWhiteSpace(stdout))
                return false;

            string[] lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                    continue;

                // Split from right into 4 fields so commas inside a GPU name (if any) stay intact.
                string[] cols = SplitCsvFromRight(line, 4);
                if (cols == null)
                    continue;

                string name = NormalizeWhitespace(cols[0]);
                bool hasUsage = TryParseDoubleLoose(cols[1], out double usagePct);
                bool hasUsed = TryParseDoubleLoose(cols[2], out double usedMib);
                bool hasTotal = TryParseDoubleLoose(cols[3], out double totalMib);

                if (string.IsNullOrWhiteSpace(name) && !hasUsage && !hasTotal)
                    continue;

                var candidate = new GpuMetrics
                {
                    Name = string.IsNullOrWhiteSpace(name) ? "NVIDIA GPU" : name,
                    HasUsage = hasUsage,
                    UsagePercent = hasUsage ? ClampPercent(usagePct) : 0.0,
                    VramUsedBytes = hasUsed && usedMib > 0 ? (ulong)(usedMib * 1024.0 * 1024.0) : 0UL,
                    VramTotalBytes = hasTotal && totalMib > 0 ? (ulong)(totalMib * 1024.0 * 1024.0) : 0UL,
                    Source = "nvidia-smi"
                };

                if (best == null || candidate.VramTotalBytes > best.VramTotalBytes)
                    best = candidate;
            }

            return best != null;
        }

        private static string[] SplitCsvFromRight(string line, int expectedFields)
        {
            var result = new string[expectedFields];
            int end = line.Length;
            for (int field = expectedFields - 1; field >= 1; field--)
            {
                int comma = line.LastIndexOf(',', end - 1);
                if (comma < 0)
                    return null;

                result[field] = line.Substring(comma + 1, end - comma - 1).Trim();
                end = comma;
            }

            result[0] = line.Substring(0, end).Trim();
            return result;
        }

        private static bool TryParseDoubleLoose(string text, out double value)
        {
            value = 0.0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string cleaned = text.Trim();
            if (cleaned.StartsWith("[", StringComparison.Ordinal) ||
                cleaned.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            cleaned = cleaned.Replace("%", string.Empty)
                             .Replace("MiB", string.Empty)
                             .Replace("MB", string.Empty)
                             .Trim();

            return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        public static List<ProcessResourceInfo> AggregateAndSelectTopProcesses(
            IEnumerable<ProcessResourceInfo> rawProcesses,
            int maxCount)
        {
            if (rawProcesses == null || maxCount <= 0)
                return new List<ProcessResourceInfo>();

            var grouped = new Dictionary<string, ProcessResourceInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcessResourceInfo item in rawProcesses)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Name))
                    continue;

                if (!grouped.TryGetValue(item.Name, out ProcessResourceInfo agg))
                {
                    grouped[item.Name] = new ProcessResourceInfo
                    {
                        Pid = item.Pid,
                        Name = item.Name,
                        InstanceCount = Math.Max(1, item.InstanceCount),
                        CpuPercent = Math.Max(0.0, item.CpuPercent),
                        MemoryBytes = Math.Max(0L, item.MemoryBytes)
                    };
                }
                else
                {
                    agg.InstanceCount += Math.Max(1, item.InstanceCount);
                    agg.CpuPercent = ClampPercent(agg.CpuPercent + Math.Max(0.0, item.CpuPercent));
                    agg.MemoryBytes += Math.Max(0L, item.MemoryBytes);
                }
            }

            return grouped.Values
                .OrderByDescending(p => Math.Round(p.CpuPercent, 1))
                .ThenByDescending(p => p.MemoryBytes)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Take(maxCount)
                .ToList();
        }

        public static string FormatBytesCompact(long bytes)
        {
            if (bytes < 0)
                bytes = 0;

            const double gib = 1024.0 * 1024.0 * 1024.0;
            const double mib = 1024.0 * 1024.0;

            if (bytes >= gib)
                return (bytes / gib).ToString("F2", CultureInfo.InvariantCulture) + " GB";
            return (bytes / mib).ToString("F0", CultureInfo.InvariantCulture) + " MB";
        }

        public static string FormatVramPair(ulong usedBytes, ulong totalBytes)
        {
            if (totalBytes == 0)
                return "N/A";

            double usedGb = BytesToGiB(usedBytes);
            double totalGb = BytesToGiB(totalBytes);
            return $"{usedGb.ToString("F1", CultureInfo.InvariantCulture)} / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GB";
        }

        public static string FormatRamPair(ulong usedBytes, ulong totalBytes)
        {
            if (totalBytes == 0)
                return "N/A";

            double usedGb = BytesToGiB(usedBytes);
            double totalGb = BytesToGiB(totalBytes);
            return $"{usedGb.ToString("F1", CultureInfo.InvariantCulture)} / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GB";
        }

        public static string FormatSpecsSummary(SystemSpecsSnapshot snapshot)
        {
            if (snapshot == null)
                return "GFN Unchained — System Specs unavailable.";

            var sb = new StringBuilder();
            sb.AppendLine("=== GFN Unchained — System Specs ===");
            if (!string.IsNullOrWhiteSpace(snapshot.OsDescription))
                sb.AppendLine($"OS    : {snapshot.OsDescription}");

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "CPU   : {0} ({1}C / {2}T) — {3:F1}%",
                snapshot.CpuName,
                snapshot.PhysicalCores,
                snapshot.LogicalThreads,
                snapshot.CpuUsagePercent));

            GpuMetrics gpu = snapshot.Gpu ?? new GpuMetrics();
            string gpuUsageText = gpu.HasUsage
                ? string.Format(CultureInfo.InvariantCulture, " — {0:F0}%", gpu.UsagePercent)
                : string.Empty;
            sb.AppendLine($"GPU   : {gpu.Name}{gpuUsageText}");

            if (gpu.VramTotalBytes > 0)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "VRAM  : {0} ({1:F0}%)",
                    FormatVramPair(gpu.VramUsedBytes, gpu.VramTotalBytes),
                    gpu.VramUsagePercent));
            }
            else
            {
                sb.AppendLine("VRAM  : N/A");
            }

            if (snapshot.RamTotalBytes > 0)
            {
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "RAM   : {0} ({1:F0}%)",
                    FormatRamPair(snapshot.RamUsedBytes, snapshot.RamTotalBytes),
                    snapshot.RamUsagePercent));
            }
            else
            {
                sb.AppendLine("RAM   : N/A");
            }

            if (!string.IsNullOrWhiteSpace(snapshot.WorkspaceDriveSummary))
                sb.AppendLine($"Drive : {snapshot.WorkspaceDriveSummary}");

            if (snapshot.TopProcesses != null && snapshot.TopProcesses.Count > 0)
            {
                IEnumerable<string> topParts = snapshot.TopProcesses.Take(5).Select(p =>
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} ({1:F1}%, {2})",
                        p.DisplayName,
                        p.CpuPercent,
                        FormatBytesCompact(p.MemoryBytes)));
                sb.AppendLine("Top   : " + string.Join(", ", topParts));
            }

            return sb.ToString().TrimEnd();
        }

        public static double BytesToGiB(long bytes) => bytes / (1024.0 * 1024.0 * 1024.0);
        public static double BytesToGiB(ulong bytes) => bytes / (1024.0 * 1024.0 * 1024.0);

        public static double ClampPercent(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
                return 0.0;
            return value > 100.0 ? 100.0 : value;
        }

        public static string NormalizeWhitespace(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            var sb = new StringBuilder(input.Length);
            bool prevSpace = false;
            foreach (char ch in input.Trim())
            {
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    prevSpace = false;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Dynamically loaded NVML wrapper (nvml.dll) with clean nvmlShutdown + FreeLibrary disposal.
        /// </summary>
        private sealed class NvmlSession : IDisposable
        {
            private const int NvmlSuccess = 0;

            [StructLayout(LayoutKind.Sequential)]
            private struct NvmlUtilization
            {
                public uint Gpu;
                public uint Memory;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct NvmlMemory
            {
                public ulong Total;
                public ulong Free;
                public ulong Used;
            }

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelInit();

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelShutdown();

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelDeviceGetCount(out uint deviceCount);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelDeviceGetHandleByIndex(uint index, out IntPtr device);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelDeviceGetName(IntPtr device, byte[] name, uint length);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate int DelDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

            private IntPtr _hModule;
            private bool _initialized;
            private IntPtr _deviceHandle;
            private string _deviceName;
            private DelShutdown _shutdown;
            private DelDeviceGetUtilizationRates _getUtilization;
            private DelDeviceGetMemoryInfo _getMemoryInfo;

            public static NvmlSession TryCreate()
            {
                IntPtr hModule = TryLoadNvmlModule();
                if (hModule == IntPtr.Zero)
                    return null;

                var session = new NvmlSession { _hModule = hModule };
                try
                {
                    var init = GetExport<DelInit>(hModule, "nvmlInit_v2") ?? GetExport<DelInit>(hModule, "nvmlInit");
                    session._shutdown = GetExport<DelShutdown>(hModule, "nvmlShutdown");
                    var getCount = GetExport<DelDeviceGetCount>(hModule, "nvmlDeviceGetCount_v2") ?? GetExport<DelDeviceGetCount>(hModule, "nvmlDeviceGetCount");
                    var getHandle = GetExport<DelDeviceGetHandleByIndex>(hModule, "nvmlDeviceGetHandleByIndex_v2") ?? GetExport<DelDeviceGetHandleByIndex>(hModule, "nvmlDeviceGetHandleByIndex");
                    var getName = GetExport<DelDeviceGetName>(hModule, "nvmlDeviceGetName");
                    session._getUtilization = GetExport<DelDeviceGetUtilizationRates>(hModule, "nvmlDeviceGetUtilizationRates");
                    session._getMemoryInfo = GetExport<DelDeviceGetMemoryInfo>(hModule, "nvmlDeviceGetMemoryInfo");

                    if (init == null || session._shutdown == null || getCount == null || getHandle == null)
                    {
                        session.Dispose();
                        return null;
                    }

                    if (init() != NvmlSuccess)
                    {
                        session.Dispose();
                        return null;
                    }

                    session._initialized = true;

                    if (getCount(out uint count) != NvmlSuccess || count == 0)
                    {
                        session.Dispose();
                        return null;
                    }

                    IntPtr bestHandle = IntPtr.Zero;
                    ulong bestTotal = 0;
                    string bestName = "NVIDIA GPU";

                    for (uint i = 0; i < count; i++)
                    {
                        if (getHandle(i, out IntPtr handle) != NvmlSuccess || handle == IntPtr.Zero)
                            continue;

                        ulong total = 0;
                        if (session._getMemoryInfo != null && session._getMemoryInfo(handle, out NvmlMemory mem) == NvmlSuccess)
                            total = mem.Total;

                        if (bestHandle == IntPtr.Zero || total > bestTotal)
                        {
                            bestHandle = handle;
                            bestTotal = total;
                            bestName = ReadDeviceName(getName, handle);
                        }
                    }

                    if (bestHandle == IntPtr.Zero)
                    {
                        session.Dispose();
                        return null;
                    }

                    session._deviceHandle = bestHandle;
                    session._deviceName = bestName;
                    return session;
                }
                catch
                {
                    session.Dispose();
                    return null;
                }
            }

            public bool TryQuery(out GpuMetrics metrics)
            {
                metrics = null;
                if (!_initialized || _deviceHandle == IntPtr.Zero)
                    return false;

                try
                {
                    bool hasUsage = false;
                    double usagePct = 0.0;
                    if (_getUtilization != null && _getUtilization(_deviceHandle, out NvmlUtilization util) == NvmlSuccess)
                    {
                        hasUsage = true;
                        usagePct = ClampPercent(util.Gpu);
                    }

                    ulong used = 0;
                    ulong total = 0;
                    bool hasMem = false;
                    if (_getMemoryInfo != null && _getMemoryInfo(_deviceHandle, out NvmlMemory mem) == NvmlSuccess)
                    {
                        used = mem.Used;
                        total = mem.Total;
                        hasMem = total > 0;
                    }

                    if (!hasUsage && !hasMem)
                        return false;

                    metrics = new GpuMetrics
                    {
                        Name = _deviceName,
                        HasUsage = hasUsage,
                        UsagePercent = usagePct,
                        VramUsedBytes = used,
                        VramTotalBytes = total,
                        Source = "NVML"
                    };
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public void Dispose()
            {
                if (_initialized && _shutdown != null)
                {
                    try { _shutdown(); } catch { }
                    _initialized = false;
                }

                if (_hModule != IntPtr.Zero)
                {
                    try { FreeLibrary(_hModule); } catch { }
                    _hModule = IntPtr.Zero;
                }
            }

            private static IntPtr TryLoadNvmlModule()
            {
                string[] candidates =
                {
                    "nvml.dll",
                    Path.Combine(Environment.SystemDirectory, "nvml.dll"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll")
                };

                foreach (string candidate in candidates)
                {
                    if (string.IsNullOrWhiteSpace(candidate))
                        continue;
                    IntPtr h = LoadLibrary(candidate);
                    if (h != IntPtr.Zero)
                        return h;
                }

                return IntPtr.Zero;
            }

            private static T GetExport<T>(IntPtr hModule, string name) where T : class
            {
                IntPtr ptr = GetProcAddress(hModule, name);
                if (ptr == IntPtr.Zero)
                    return null;
                return Marshal.GetDelegateForFunctionPointer(ptr, typeof(T)) as T;
            }

            private static string ReadDeviceName(DelDeviceGetName getName, IntPtr handle)
            {
                if (getName == null)
                    return "NVIDIA GPU";

                byte[] buf = new byte[128];
                if (getName(handle, buf, (uint)buf.Length) != NvmlSuccess)
                    return "NVIDIA GPU";

                int len = Array.IndexOf(buf, (byte)0);
                if (len < 0)
                    len = buf.Length;
                string name = Encoding.UTF8.GetString(buf, 0, len);
                return string.IsNullOrWhiteSpace(name) ? "NVIDIA GPU" : NormalizeWhitespace(name);
            }
        }
    }
}
