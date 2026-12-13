using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using OpenGFN.Core;

namespace OpenGFN.Steam
{
    internal static class SteamDetach
    {
        private static readonly object DisarmGate = new object();
        private static readonly string[] HookedModules = { "ntdll.dll", "kernelbase.dll", "kernel32.dll" };
        private static readonly string[] HookedProcs =
        {
            "NtCreateUserProcess",
            "NtCreateUserProcessEx",
            "CreateProcessInternalW",
            "CreateProcessInternalA",
            "CreateProcessW",
            "CreateProcessA",
            "CreateProcessAsUserW",
            "CreateProcessAsUserA",
            "WinExec",
            "GetProcAddress"
        };

        private const uint Th32CsSnapThread = 0x00000004;
        private const uint ThreadSuspendAccess = 0x0042;
        private const uint MemCommit = 0x1000;
        private const uint PageGuard = 0x100;
        private const uint PageReadWrite = 0x04;
        private const uint PageExecuteReadWrite = 0x40;
        private const int ThreadQuerySetWin32StartAddress = 9;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        /// <summary>
        /// Cleans Steam-injected variables and Steam PATH entries from a child ProcessStartInfo
        /// WITHOUT mutating OpenGFN's own process environment (preserving shader caches if Steam is restarted).
        /// </summary>
        public static void ApplyCleanEnvironment(ProcessStartInfo psi)
        {
            if (psi == null)
                throw new ArgumentNullException(nameof(psi));

            psi.UseShellExecute = false;

            StringDictionary env = psi.EnvironmentVariables;
            var toRemove = new List<string>();
            string pathKey = null;

            foreach (string key in env.Keys)
            {
                if (string.IsNullOrEmpty(key))
                    continue;

                if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                {
                    pathKey = key;
                    continue;
                }

                string value = env[key] ?? string.Empty;
                if (IsSteamVariable(key) || ValuePointsAtSteam(value))
                {
                    toRemove.Add(key);
                }
            }

            foreach (string key in toRemove)
            {
                env.Remove(key);
            }

            if (pathKey != null)
            {
                env[pathKey] = CleanPathValue(env[pathKey]);
            }
        }

        public static string CleanPathValue(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath))
                return string.Empty;

            string[] kept = rawPath
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => !ValuePointsAtSteam(entry))
                .ToArray();

            return string.Join(";", kept);
        }

        public static bool IsSteamTrackingVariable(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            string upper = name.ToUpperInvariant();
            return upper.Contains("STEAM") ||
                   upper.Contains("VALVE") ||
                   upper.Equals("LD_PRELOAD", StringComparison.Ordinal) ||
                   upper.StartsWith("PRESSURE_VESSEL", StringComparison.Ordinal) ||
                   upper.StartsWith("FPS_BROWSER_", StringComparison.Ordinal);
        }

        public static bool IsSteamVariable(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            if (IsSteamTrackingVariable(name))
                return true;

            string upper = name.ToUpperInvariant();
            return upper.StartsWith("FOSSILIZE_", StringComparison.Ordinal) ||
                   upper.StartsWith("MESA_", StringComparison.Ordinal) ||
                   upper.StartsWith("AMD_VK_", StringComparison.Ordinal) ||
                   upper.StartsWith("__GL_SHADER_", StringComparison.Ordinal) ||
                   upper.StartsWith("DXVK_STATE_CACHE", StringComparison.Ordinal) ||
                   upper.StartsWith("SDL_GAMECONTROLLER_", StringComparison.Ordinal);
        }

        public static bool ValuePointsAtSteam(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            return value.IndexOf("\\steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("\\.steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/.steam", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("\\valve", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   value.IndexOf("/valve", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Disarms Steam Overlay's CreateProcess* inline and IAT hooks so child processes
        /// do not get GameOverlayRenderer64.dll injected, while keeping the overlay DLL
        /// safely mapped in memory (never calling FreeLibrary, which would unmap active trampolines).
        /// </summary>
        public static void DisarmOverlay()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                ModuleSpan[] spans = FindOverlayModules();
                if (spans.Length == 0)
                    return;

                lock (DisarmGate)
                {
                    IntPtr[] paused = SuspendOverlayThreads(spans);
                    int removed = 0;
                    try
                    {
                        removed += RestoreInlineHooks(spans);
                        removed += RestoreImportHooks(spans);
                    }
                    finally
                    {
                        ResumeThreads(paused);
                    }

                    if (removed > 0)
                        Logger.Success($"Disarmed {removed} Steam Overlay process hook(s) while keeping module mapped.");
                    else
                        Logger.Info("Steam Overlay loaded; no active process hooks required patching.");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Overlay hook disarm skipped safely: {ex.Message}");
            }
        }

        /// <summary>
        /// Starts a child process with Steam environment variables and Steam PATH entries stripped.
        /// </summary>
        public static Process StartClean(ProcessStartInfo psi)
        {
            ApplyCleanEnvironment(psi);
            return Process.Start(psi);
        }

        /// <summary>
        /// Returns true when the current process was launched under Steam (either GameOverlayRenderer
        /// is loaded or SteamAppId/SteamGameId tracking variables are present).
        /// </summary>
        public static bool IsRunningUnderSteam()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamAppId")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamGameId")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamOverlayGameId")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SteamClientLaunch")))
            {
                return true;
            }

            try
            {
                return FindOverlayModules().Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Builds a Windows CREATE_UNICODE_ENVIRONMENT double-null-terminated environment block
        /// with Steam app-tracking variables removed so the detached process is not linked to Steam.
        /// Preserves GPU shader-cache variables when preserveShaderCache is true.
        /// </summary>
        public static string BuildDetachedEnvironmentBlock(
            IDictionary<string, string> sourceEnv,
            bool preserveShaderCache = true)
        {
            var filtered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (sourceEnv != null)
            {
                foreach (KeyValuePair<string, string> kv in sourceEnv)
                {
                    if (string.IsNullOrEmpty(kv.Key))
                        continue;

                    if (kv.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                    {
                        filtered[kv.Key] = CleanPathValue(kv.Value ?? string.Empty);
                        continue;
                    }

                    bool isBlockedKey = preserveShaderCache
                        ? IsSteamTrackingVariable(kv.Key)
                        : IsSteamVariable(kv.Key);
                    if (isBlockedKey || ValuePointsAtSteam(kv.Value ?? string.Empty))
                        continue;

                    filtered[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            var sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in filtered)
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            }
            if (sb.Length == 0)
                sb.Append('\0');
            sb.Append('\0');
            return sb.ToString();
        }

        /// <summary>
        /// Builds a quoted Win32 command line for re-launching GFNUnchained.exe in a detached mode
        /// while preserving any user CLI arguments (stripping prior detach flags).
        /// </summary>
        public static string BuildDetachedCommandLine(string exePath, string modeFlag, IEnumerable<string> originalArgs)
        {
            var parts = new List<string> { QuoteWin32Arg(exePath) };
            if (!string.IsNullOrWhiteSpace(modeFlag))
                parts.Add(modeFlag);

            if (originalArgs != null)
            {
                foreach (string arg in originalArgs)
                {
                    if (string.Equals(arg, "--detached", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(arg, "--detach-trampoline", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    parts.Add(QuoteWin32Arg(arg));
                }
            }

            return string.Join(" ", parts);
        }

        private static string QuoteWin32Arg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
                return "\"\"";

            bool needsQuotes = false;
            foreach (char c in arg)
            {
                if (char.IsWhiteSpace(c) || c == '"')
                {
                    needsQuotes = true;
                    break;
                }
            }

            if (!needsQuotes)
                return arg;

            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// Spawns a detached instance of GFNUnchained.exe with zero inherited handles, a clean
        /// Steam-free environment block, and CREATE_BREAKAWAY_FROM_JOB (with automatic fallback if
        /// the parent job forbids breakaway). Caller must call DisarmOverlay() first so Steam's
        /// CreateProcess hooks do not inject GameOverlayRenderer64.dll into the child.
        /// </summary>
        public static bool LaunchDetachedSelf(
            string exePath,
            string modeFlag,
            IEnumerable<string> originalArgs,
            string workingDirectory,
            bool createNewConsole)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || string.IsNullOrWhiteSpace(exePath))
                return false;

            var currentEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string k = entry.Key as string;
                if (!string.IsNullOrEmpty(k))
                    currentEnv[k] = entry.Value as string ?? string.Empty;
            }

            string envBlock = BuildDetachedEnvironmentBlock(currentEnv, preserveShaderCache: true);
            byte[] envBytes = Encoding.Unicode.GetBytes(envBlock);
            IntPtr envPtr = Marshal.AllocHGlobal(envBytes.Length);
            try
            {
                Marshal.Copy(envBytes, 0, envPtr, envBytes.Length);

                string cmdLine = BuildDetachedCommandLine(exePath, modeFlag, originalArgs);
                uint baseFlags = CREATE_UNICODE_ENVIRONMENT | (createNewConsole ? CREATE_NEW_CONSOLE : CREATE_NO_WINDOW);

                if (TryCreateDetachedProcess(exePath, cmdLine, workingDirectory, envPtr, baseFlags | CREATE_BREAKAWAY_FROM_JOB))
                    return true;

                // Retry without CREATE_BREAKAWAY_FROM_JOB if a parent Job Object forbids breakaway.
                return TryCreateDetachedProcess(exePath, cmdLine, workingDirectory, envPtr, baseFlags);
            }
            finally
            {
                Marshal.FreeHGlobal(envPtr);
            }
        }

        private static bool TryCreateDetachedProcess(
            string exePath,
            string commandLine,
            string workingDirectory,
            IntPtr envPtr,
            uint creationFlags)
        {
            var si = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            var cmdBuffer = new StringBuilder(commandLine);

            bool ok = CreateProcessW(
                exePath,
                cmdBuffer,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                creationFlags,
                envPtr,
                string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                ref si,
                out ProcessInformation pi);

            if (!ok)
                return false;

            if (pi.hThread != IntPtr.Zero)
                CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero)
                CloseHandle(pi.hProcess);
            return true;
        }

        public static int HookLength(byte[] mem)
        {
            if (mem == null)
                return 0;
            if (mem.Length >= 12 && mem[0] == 0x48 && mem[1] == 0xB8 && mem[10] == 0xFF && mem[11] == 0xE0)
                return 12;
            if (mem.Length >= 13 && mem[0] == 0x49 && mem[1] == 0xBB && mem[10] == 0x41 && mem[11] == 0xFF && mem[12] == 0xE3)
                return 13;
            if (mem.Length >= 14 && mem[0] == 0xFF && mem[1] == 0x25 && mem[2] == 0 && mem[3] == 0 && mem[4] == 0 && mem[5] == 0)
                return 14;
            if (mem.Length >= 5 && mem[0] == 0xE9)
                return 5;
            if (mem.Length >= 6 && mem[0] == 0xFF && mem[1] == 0x25)
                return 6;
            return 16;
        }

        public static byte[] ReadPeFileRangeByRva(byte[] file, uint rva, int count)
        {
            if (file == null || file.Length < 0x40 || count <= 0)
                return null;

            int pe = BitConverter.ToInt32(file, 0x3C);
            if (pe <= 0 || pe + 24 >= file.Length)
                return null;
            if (BitConverter.ToUInt32(file, pe) != 0x00004550)
                return null;

            ushort sections = BitConverter.ToUInt16(file, pe + 6);
            ushort optionalSize = BitConverter.ToUInt16(file, pe + 20);
            int sectionTable = pe + 24 + optionalSize;

            for (int i = 0; i < sections; i++)
            {
                int offset = sectionTable + (i * 40);
                if (offset < 0 || offset + 24 > file.Length)
                    return null;

                uint virtualSize = BitConverter.ToUInt32(file, offset + 8);
                uint virtualAddress = BitConverter.ToUInt32(file, offset + 12);
                uint rawSize = BitConverter.ToUInt32(file, offset + 16);
                uint rawPointer = BitConverter.ToUInt32(file, offset + 20);
                uint span = Math.Max(virtualSize, rawSize);

                if (rva < virtualAddress || rva >= virtualAddress + span)
                    continue;

                uint delta = rva - virtualAddress;
                if (delta >= rawSize)
                    return null;

                int filePosition = (int)(rawPointer + delta);
                if (filePosition < 0 || filePosition + count > file.Length)
                    return null;

                var data = new byte[count];
                Buffer.BlockCopy(file, filePosition, data, 0, count);
                return data;
            }

            return null;
        }

        private static int RestoreInlineHooks(ModuleSpan[] overlay)
        {
            int removed = 0;
            var fileCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            foreach (string modName in HookedModules)
            {
                IntPtr module = GetModuleHandle(modName);
                if (module == IntPtr.Zero)
                    continue;

                if (!GetModuleInformation(GetCurrentProcess(), module, out ModuleInfo info, (uint)Marshal.SizeOf(typeof(ModuleInfo))))
                    continue;

                long moduleStart = module.ToInt64();
                long moduleEnd = moduleStart + info.SizeOfImage;
                byte[] fileBytes = ReadModuleFile(module, fileCache);
                if (fileBytes == null)
                    continue;

                foreach (string procName in HookedProcs)
                {
                    IntPtr proc = GetProcAddress(module, procName);
                    if (proc == IntPtr.Zero)
                        continue;

                    long procAddress = proc.ToInt64();
                    if (procAddress < moduleStart || procAddress >= moduleEnd)
                        continue;

                    uint rva = (uint)(procAddress - moduleStart);
                    byte[] live = ReadBytes(proc, 32);
                    byte[] original = ReadPeFileRangeByRva(fileBytes, rva, 32);
                    if (live == null || original == null || live.Length < 16 || original.Length < 16)
                        continue;
                    if (live[0] == original[0] && live[1] == original[1])
                        continue;
                    if (!LeadsToOverlay((ulong)procAddress, overlay, 3, 0))
                        continue;

                    int length = HookLength(live);
                    if (length <= 0 || length > original.Length)
                        continue;

                    var restore = new byte[length];
                    Buffer.BlockCopy(original, 0, restore, 0, length);
                    if (WriteBytes(proc, restore))
                        removed++;
                }
            }

            return removed;
        }

        private static int RestoreImportHooks(ModuleSpan[] overlay)
        {
            var modules = new IntPtr[512];
            if (!EnumProcessModules(GetCurrentProcess(), modules, (uint)(modules.Length * IntPtr.Size), out uint needed))
                return 0;

            int count = Math.Min((int)(needed / (uint)IntPtr.Size), modules.Length);
            var targetNames = new HashSet<string>(HookedProcs, StringComparer.OrdinalIgnoreCase);
            int removed = 0;

            for (int i = 0; i < count; i++)
            {
                try
                {
                    if (AddressInSpans((ulong)modules[i].ToInt64(), overlay))
                        continue;
                    removed += RestoreModuleImports(modules[i], targetNames, overlay);
                }
                catch
                {
                    // Skip modules with non-standard PE headers.
                }
            }

            return removed;
        }

        private static int RestoreModuleImports(IntPtr module, HashSet<string> names, ModuleSpan[] overlay)
        {
            if (!GetModuleInformation(GetCurrentProcess(), module, out ModuleInfo info, (uint)Marshal.SizeOf(typeof(ModuleInfo))))
                return 0;

            long baseAddress = module.ToInt64();
            long end = baseAddress + info.SizeOfImage;

            if (!TryReadInt32(baseAddress + 0x3C, end, out int peOffset) || peOffset <= 0)
                return 0;

            long pe = baseAddress + peOffset;
            if (!TryReadUInt16(pe + 24, end, out ushort magic) || magic != 0x20B)
                return 0;

            if (!TryReadUInt32(pe + 144, end, out uint importRva) || importRva == 0)
                return 0;

            int removed = 0;
            for (int descriptor = 0; descriptor < 4096; descriptor++)
            {
                long descriptorAddress = baseAddress + importRva + (descriptor * 20);
                if (!TryReadUInt32(descriptorAddress, end, out uint nameTableRva) ||
                    !TryReadUInt32(descriptorAddress + 16, end, out uint addressTableRva))
                    break;
                if (nameTableRva == 0 && addressTableRva == 0)
                    break;
                if (nameTableRva == 0)
                    nameTableRva = addressTableRva;

                for (int index = 0; index < 16384; index++)
                {
                    long nameEntry = baseAddress + nameTableRva + (index * 8L);
                    long addressEntry = baseAddress + addressTableRva + (index * 8L);
                    if (!TryReadInt64(nameEntry, end, out long thunk) || thunk == 0)
                        break;
                    if ((ulong)thunk >= 0x8000000000000000UL)
                        continue;

                    string procName = ReadAnsi(baseAddress + (thunk & 0x7FFFFFFF) + 2, end, 64);
                    if (procName == null || !names.Contains(procName))
                        continue;

                    if (!TryReadInt64(addressEntry, end, out long currentValue))
                        continue;
                    if (!LeadsToOverlay((ulong)currentValue, overlay, 2, 0))
                        continue;

                    IntPtr real = ResolveReal(procName);
                    if (real == IntPtr.Zero || real.ToInt64() == currentValue)
                        continue;
                    if (LeadsToOverlay((ulong)real.ToInt64(), overlay, 1, 0))
                        continue;
                    if (WritePointer(new IntPtr(addressEntry), real))
                        removed++;
                }
            }

            return removed;
        }

        private static IntPtr ResolveReal(string procName)
        {
            foreach (string mod in HookedModules)
            {
                IntPtr module = GetModuleHandle(mod);
                if (module == IntPtr.Zero)
                    continue;
                IntPtr proc = GetProcAddress(module, procName);
                if (proc != IntPtr.Zero)
                    return proc;
            }
            return IntPtr.Zero;
        }

        private static byte[] ReadModuleFile(IntPtr module, Dictionary<string, byte[]> cache)
        {
            var sb = new StringBuilder(1024);
            if (GetModuleFileName(module, sb, sb.Capacity) == 0)
                return null;

            string filePath = sb.ToString();
            if (cache.TryGetValue(filePath, out byte[] cached))
                return cached;

            try
            {
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length <= 0 || stream.Length > 32 * 1024 * 1024)
                        return null;
                    var bytes = new byte[stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int got = stream.Read(bytes, offset, bytes.Length - offset);
                        if (got <= 0)
                            return null;
                        offset += got;
                    }
                    cache[filePath] = bytes;
                    return bytes;
                }
            }
            catch
            {
                return null;
            }
        }

        private static bool LeadsToOverlay(ulong address, ModuleSpan[] overlay, int depth, int guard)
        {
            if (address == 0 || guard > 8)
                return false;
            if (AddressInSpans(address, overlay))
                return true;
            if (depth < 0)
                return false;

            byte[] code = ReadBytes(new IntPtr((long)address), 48);
            if (code == null || code.Length < 8)
                return false;

            for (int i = 0; i + 8 <= code.Length; i++)
            {
                ulong candidate = (ulong)BitConverter.ToInt64(code, i);
                if (AddressInSpans(candidate, overlay))
                    return true;
            }

            for (int i = 0; i + 5 <= code.Length; i++)
            {
                if (code[i] == 0xE8 || code[i] == 0xE9)
                {
                    int relative = BitConverter.ToInt32(code, i + 1);
                    ulong destination = (ulong)((long)address + i + 5 + relative);
                    if (LeadsToOverlay(destination, overlay, depth - 1, guard + 1))
                        return true;
                }

                if (i + 6 <= code.Length && code[i] == 0xFF && code[i + 1] == 0x25)
                {
                    int relative = BitConverter.ToInt32(code, i + 2);
                    long slot = (long)address + i + 6 + relative;
                    byte[] pointer = ReadBytes(new IntPtr(slot), 8);
                    if (pointer != null && pointer.Length == 8)
                    {
                        ulong destination = (ulong)BitConverter.ToInt64(pointer, 0);
                        if (LeadsToOverlay(destination, overlay, depth - 1, guard + 1))
                            return true;
                    }
                }
            }

            return false;
        }

        private static byte[] ReadBytes(IntPtr address, int count)
        {
            if (address == IntPtr.Zero || count <= 0)
                return null;

            if (VirtualQuery(address, out MemoryBasicInformation info, (UIntPtr)Marshal.SizeOf(typeof(MemoryBasicInformation))) == UIntPtr.Zero)
                return null;
            if (info.State != MemCommit || !IsReadable(info.Protect))
                return null;

            long regionEnd = info.BaseAddress.ToInt64() + info.RegionSize.ToInt64();
            long available = regionEnd - address.ToInt64();
            if (available <= 0)
                return null;
            if (available < count)
                count = (int)available;

            var buffer = new byte[count];
            Marshal.Copy(address, buffer, 0, count);
            return buffer;
        }

        private static bool IsReadable(uint protect)
        {
            if ((protect & PageGuard) != 0)
                return false;

            uint page = protect & 0xFF;
            return page == 0x02 || page == 0x04 || page == 0x08 ||
                   page == 0x10 || page == 0x20 || page == 0x40 || page == 0x80;
        }

        private static bool WriteBytes(IntPtr address, byte[] data)
        {
            if (!VirtualProtect(address, (UIntPtr)data.Length, PageExecuteReadWrite, out uint oldProtect))
                return false;

            Marshal.Copy(data, 0, address, data.Length);
            FlushInstructionCache(GetCurrentProcess(), address, (UIntPtr)data.Length);
            VirtualProtect(address, (UIntPtr)data.Length, oldProtect, out _);
            return true;
        }

        private static bool WritePointer(IntPtr slot, IntPtr value)
        {
            if (!VirtualProtect(slot, (UIntPtr)IntPtr.Size, PageReadWrite, out uint oldProtect))
                return false;

            Marshal.WriteIntPtr(slot, value);
            VirtualProtect(slot, (UIntPtr)IntPtr.Size, oldProtect, out _);
            return true;
        }

        private static bool TryReadInt32(long address, long end, out int value)
        {
            value = 0;
            if (address <= 0 || address + 4 > end || ReadBytes(new IntPtr(address), 4) == null)
                return false;
            value = Marshal.ReadInt32(new IntPtr(address));
            return true;
        }

        private static bool TryReadUInt16(long address, long end, out ushort value)
        {
            value = 0;
            if (address <= 0 || address + 2 > end || ReadBytes(new IntPtr(address), 2) == null)
                return false;
            value = (ushort)Marshal.ReadInt16(new IntPtr(address));
            return true;
        }

        private static bool TryReadUInt32(long address, long end, out uint value)
        {
            value = 0;
            if (address <= 0 || address + 4 > end || ReadBytes(new IntPtr(address), 4) == null)
                return false;
            value = (uint)Marshal.ReadInt32(new IntPtr(address));
            return true;
        }

        private static bool TryReadInt64(long address, long end, out long value)
        {
            value = 0;
            if (address <= 0 || address + 8 > end || ReadBytes(new IntPtr(address), 8) == null)
                return false;
            value = Marshal.ReadInt64(new IntPtr(address));
            return true;
        }

        private static string ReadAnsi(long address, long end, int max)
        {
            byte[] buf = ReadBytes(new IntPtr(address), (int)Math.Min(max, Math.Max(0, end - address)));
            if (buf == null)
                return null;

            var chars = new char[buf.Length];
            int length = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                byte value = buf[i];
                if (value == 0)
                    return new string(chars, 0, length);
                if (value < 32 || value > 126)
                    return null;
                chars[length++] = (char)value;
            }
            return null;
        }

        private static ModuleSpan[] FindOverlayModules()
        {
            string[] names = { "GameOverlayRenderer64.dll", "GameOverlayRenderer.dll" };
            var found = new List<ModuleSpan>();
            foreach (string name in names)
            {
                IntPtr module = GetModuleHandle(name);
                if (module == IntPtr.Zero)
                    continue;

                if (!GetModuleInformation(GetCurrentProcess(), module, out ModuleInfo info, (uint)Marshal.SizeOf(typeof(ModuleInfo))))
                    continue;

                ulong start = (ulong)info.BaseOfDll.ToInt64();
                found.Add(new ModuleSpan { Start = start, End = start + info.SizeOfImage });
            }
            return found.ToArray();
        }

        private static IntPtr[] SuspendOverlayThreads(ModuleSpan[] spans)
        {
            var paused = new List<IntPtr>();
            uint self = GetCurrentThreadId();
            foreach (uint tid in SnapshotThreadIds())
            {
                if (tid == self)
                    continue;

                IntPtr handle = OpenThread(ThreadSuspendAccess, false, tid);
                if (handle == IntPtr.Zero)
                    continue;

                if (!TryGetStartAddress(handle, out ulong start) || !AddressInSpans(start, spans))
                {
                    CloseHandle(handle);
                    continue;
                }

                if (SuspendThread(handle) == 0xFFFFFFFF)
                {
                    CloseHandle(handle);
                    continue;
                }

                paused.Add(handle);
            }
            return paused.ToArray();
        }

        private static void ResumeThreads(IntPtr[] handles)
        {
            foreach (IntPtr h in handles)
            {
                ResumeThread(h);
                CloseHandle(h);
            }
        }

        private static uint[] SnapshotThreadIds()
        {
            var ids = new List<uint>();
            IntPtr snapshot = CreateToolhelp32Snapshot(Th32CsSnapThread, 0);
            if (snapshot == InvalidHandle)
                return ids.ToArray();

            try
            {
                uint pid = GetCurrentProcessId();
                var entry = new ThreadEntry { Size = (uint)Marshal.SizeOf(typeof(ThreadEntry)) };
                if (!Thread32First(snapshot, ref entry))
                    return ids.ToArray();

                do
                {
                    if (entry.OwnerProcessId == pid)
                        ids.Add(entry.ThreadId);
                    entry.Size = (uint)Marshal.SizeOf(typeof(ThreadEntry));
                }
                while (Thread32Next(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return ids.ToArray();
        }

        private static bool TryGetStartAddress(IntPtr thread, out ulong start)
        {
            start = 0;
            int status = NtQueryInformationThread(thread, ThreadQuerySetWin32StartAddress, out IntPtr value, (IntPtr)IntPtr.Size, IntPtr.Zero);
            if (status != 0)
                return false;
            start = (ulong)value.ToInt64();
            return true;
        }

        private static bool AddressInSpans(ulong address, ModuleSpan[] spans)
        {
            for (int i = 0; i < spans.Length; i++)
            {
                if (address >= spans[i].Start && address < spans[i].End)
                    return true;
            }
            return false;
        }

        private struct ModuleSpan
        {
            public ulong Start;
            public ulong End;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModuleInfo
        {
            public IntPtr BaseOfDll;
            public uint SizeOfImage;
            public IntPtr EntryPoint;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ThreadEntry
        {
            public uint Size;
            public uint Usage;
            public uint ThreadId;
            public uint OwnerProcessId;
            public int BasePriority;
            public int DeltaPriority;
            public uint Flags;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileName(IntPtr hModule, StringBuilder lpFilename, int nSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenThread(uint dwDesiredAccess, bool bInheritHandle, uint dwThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SuspendThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern UIntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, UIntPtr length);

        [DllImport("kernel32.dll")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationThread(IntPtr threadHandle, int threadInformationClass, out IntPtr threadInformation, IntPtr threadInformationLength, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Thread32First(IntPtr hSnapshot, ref ThreadEntry lpte);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Thread32Next(IntPtr hSnapshot, ref ThreadEntry lpte);

        private const uint CREATE_NEW_CONSOLE = 0x00000010;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
        private const uint CREATE_NO_WINDOW = 0x08000000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref StartupInfo lpStartupInfo,
            out ProcessInformation lpProcessInformation);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetModuleInformation(IntPtr hProcess, IntPtr hModule, out ModuleInfo lpmodinfo, uint cb);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EnumProcessModules(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded);
    }
}
