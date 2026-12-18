using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OpenGFN.Installers
{
    internal sealed class WinRustShortcutSpec
    {
        public string Name { get; }
        public string ExeName { get; }
        public string Arguments { get; }
        public int IconIndex { get; }

        public WinRustShortcutSpec(string name, string exeName, string arguments = null, int iconIndex = 0)
        {
            Name = name;
            ExeName = exeName;
            Arguments = arguments;
            IconIndex = iconIndex;
        }
    }

    /// <summary>
    /// Extracts standalone, non-admin portable WinRust tools directly from the official
    /// Lemxy/WinRust single-file PE installer (which embeds raw PE binaries via Rust include_bytes!).
    /// Avoids running the UAC/Program-Files/HKLM outer installer on non-admin GeForce NOW VMs.
    /// </summary>
    internal static class WinRustPayloadExtractor
    {
        private struct PeSection
        {
            public string Name;
            public uint VirtualAddress;
            public uint RawPointer;
            public uint RawSize;
        }

        // Non-admin standalone GUI apps and topbar companion helpers embedded in WinRust.exe.
        // Excludes admin/system-modifying binaries (debloat.exe, purge.exe, rs-shell.exe, rs.exe, rs-launcher.exe).
        public static readonly HashSet<string> PortablePayloadNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "rust-explorer.exe",
            "topbar.exe",
            "oxid-settings.exe",
            "reshell.exe",
            "rs-du.exe",
            "wiztree.exe",
            "photoview.exe",
            "Task manager.exe",
            "wintools.exe",
            "rust-settings.exe"
        };

        public static readonly WinRustShortcutSpec[] DesktopShortcuts =
        {
            new WinRustShortcutSpec("WinRust Explorer", "rust-explorer.exe"),
            new WinRustShortcutSpec("WinRust Taskbar", "topbar.exe"),
            new WinRustShortcutSpec("WinRust Disk", "wiztree.exe"),
            new WinRustShortcutSpec("WinRust PhotoView", "photoview.exe"),
            new WinRustShortcutSpec("WinRust Task Manager", "Task manager.exe"),
            new WinRustShortcutSpec("WinRust Notepad", "wintools.exe", "notepad", iconIndex: 0),
            new WinRustShortcutSpec("WinRust Calculator", "wintools.exe", "calc", iconIndex: 1)
        };

        public static Dictionary<string, (int Offset, int Length)> FindEmbeddedPayloads(byte[] peBytes)
        {
            var results = new Dictionary<string, (int Offset, int Length)>(StringComparer.OrdinalIgnoreCase);
            if (peBytes == null || peBytes.Length < 0x100)
                return results;

            // Validate DOS ("MZ") and PE32+ ("PE\0\0", magic 0x20B) headers
            if (peBytes[0] != (byte)'M' || peBytes[1] != (byte)'Z')
                return results;

            int peOffset = ReadInt32(peBytes, 0x3C);
            if (peOffset < 0x40 || peOffset + 0x108 > peBytes.Length)
                return results;

            if (peBytes[peOffset] != (byte)'P' ||
                peBytes[peOffset + 1] != (byte)'E' ||
                peBytes[peOffset + 2] != 0 ||
                peBytes[peOffset + 3] != 0)
                return results;

            ushort numSections = ReadUInt16(peBytes, peOffset + 6);
            ushort optHeaderSize = ReadUInt16(peBytes, peOffset + 20);
            int optOffset = peOffset + 24;
            if (optHeaderSize < 0x70 || optOffset + optHeaderSize > peBytes.Length)
                return results;

            ushort optMagic = ReadUInt16(peBytes, optOffset);
            if (optMagic != 0x20B) // PE32+ (x64)
                return results;

            ulong imageBase = ReadUInt64(peBytes, optOffset + 24);
            int sectionTableOffset = optOffset + optHeaderSize;
            if (sectionTableOffset + (numSections * 40) > peBytes.Length)
                return results;

            var sections = new PeSection[numSections];
            for (int i = 0; i < numSections; i++)
            {
                int o = sectionTableOffset + (i * 40);
                string secName = Encoding.ASCII.GetString(peBytes, o, 8).TrimEnd('\0');
                uint virtualAddress = ReadUInt32(peBytes, o + 12);
                uint rawSize = ReadUInt32(peBytes, o + 16);
                uint rawPointer = ReadUInt32(peBytes, o + 20);
                sections[i] = new PeSection
                {
                    Name = secName,
                    VirtualAddress = virtualAddress,
                    RawPointer = rawPointer,
                    RawSize = rawSize
                };
            }

            // Scan .rdata and .data for Rust static PAYLOAD table entries:
            // (&str, &[u8]) == (ulong nameVa, ulong nameLen, ulong dataVa, ulong dataLen)
            for (int s = 0; s < sections.Length; s++)
            {
                PeSection sec = sections[s];
                if (!string.Equals(sec.Name, ".rdata", StringComparison.Ordinal) &&
                    !string.Equals(sec.Name, ".data", StringComparison.Ordinal))
                    continue;

                long start = sec.RawPointer;
                long end = Math.Min((long)peBytes.Length, start + sec.RawSize) - 32;
                for (long off = start; off <= end; off += 8)
                {
                    int ioff = (int)off;
                    ulong nameVa = ReadUInt64(peBytes, ioff);
                    ulong nameLen = ReadUInt64(peBytes, ioff + 8);
                    ulong dataVa = ReadUInt64(peBytes, ioff + 16);
                    ulong dataLen = ReadUInt64(peBytes, ioff + 24);

                    if (nameLen < 5 || nameLen > 48 || dataLen < 128 || dataLen > (ulong)peBytes.Length)
                        continue;

                    int nameOff = VaToFileOffset(nameVa, imageBase, sections);
                    int dataOff = VaToFileOffset(dataVa, imageBase, sections);
                    if (nameOff < 0 || dataOff < 0)
                        continue;

                    if ((long)nameOff + (long)nameLen > peBytes.Length ||
                        (long)dataOff + (long)dataLen > peBytes.Length)
                        continue;

                    if (!IsPrintableAsciiExeName(peBytes, nameOff, (int)nameLen))
                        continue;

                    if (!HasValidEmbeddedPeHeader(peBytes, dataOff, (int)dataLen))
                        continue;

                    string fileName = Encoding.ASCII.GetString(peBytes, nameOff, (int)nameLen);
                    if (!results.ContainsKey(fileName))
                        results[fileName] = (dataOff, (int)dataLen);
                }
            }

            return results;
        }

        public static int ExtractPortableApps(string winRustExePath, string outputDir)
        {
            byte[] peBytes = File.ReadAllBytes(winRustExePath);
            Dictionary<string, (int Offset, int Length)> payloads = FindEmbeddedPayloads(peBytes);
            Directory.CreateDirectory(outputDir);

            int extracted = 0;
            foreach (KeyValuePair<string, (int Offset, int Length)> kv in payloads)
            {
                if (!PortablePayloadNames.Contains(kv.Key))
                    continue;

                string safeName = Path.GetFileName(kv.Key);
                if (string.IsNullOrWhiteSpace(safeName))
                    continue;

                string destPath = Path.Combine(outputDir, safeName);
                using (FileStream fs = File.Create(destPath))
                {
                    fs.Write(peBytes, kv.Value.Offset, kv.Value.Length);
                }
                extracted++;
            }

            if (extracted == 0)
                throw new InvalidDataException("No non-admin portable WinRust binaries found inside WinRust installer payload.");

            return extracted;
        }

        private static int VaToFileOffset(ulong va, ulong imageBase, PeSection[] sections)
        {
            if (va < imageBase)
                return -1;

            ulong rva = va - imageBase;
            for (int i = 0; i < sections.Length; i++)
            {
                PeSection sec = sections[i];
                if (rva >= sec.VirtualAddress && rva < (ulong)sec.VirtualAddress + sec.RawSize)
                {
                    ulong fileOff = sec.RawPointer + (rva - sec.VirtualAddress);
                    return fileOff <= int.MaxValue ? (int)fileOff : -1;
                }
            }

            return -1;
        }

        private static bool IsPrintableAsciiExeName(byte[] bytes, int offset, int length)
        {
            if (length < 5)
                return false;

            // Check ".exe" suffix (case-insensitive)
            int s = offset + length - 4;
            if (bytes[s] != (byte)'.' ||
                (bytes[s + 1] != (byte)'e' && bytes[s + 1] != (byte)'E') ||
                (bytes[s + 2] != (byte)'x' && bytes[s + 2] != (byte)'X') ||
                (bytes[s + 3] != (byte)'e' && bytes[s + 3] != (byte)'E'))
                return false;

            for (int i = 0; i < length; i++)
            {
                byte b = bytes[offset + i];
                if (b < 0x20 || b > 0x7E || b == (byte)'\\' || b == (byte)'/' || b == (byte)':')
                    return false;
            }

            return true;
        }

        private static bool HasValidEmbeddedPeHeader(byte[] bytes, int dataOff, int dataLen)
        {
            if (dataLen < 0x44)
                return false;

            if (bytes[dataOff] != (byte)'M' || bytes[dataOff + 1] != (byte)'Z')
                return false;

            int embeddedPeOff = ReadInt32(bytes, dataOff + 0x3C);
            if (embeddedPeOff < 0x40 || embeddedPeOff + 4 > dataLen)
                return false;

            int sigOff = dataOff + embeddedPeOff;
            return bytes[sigOff] == (byte)'P' &&
                   bytes[sigOff + 1] == (byte)'E' &&
                   bytes[sigOff + 2] == 0 &&
                   bytes[sigOff + 3] == 0;
        }

        private static ushort ReadUInt16(byte[] b, int o) =>
            (ushort)(b[o] | (b[o + 1] << 8));

        private static uint ReadUInt32(byte[] b, int o) =>
            (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

        private static int ReadInt32(byte[] b, int o) =>
            unchecked((int)ReadUInt32(b, o));

        private static ulong ReadUInt64(byte[] b, int o) =>
            ReadUInt32(b, o) | ((ulong)ReadUInt32(b, o + 4) << 32);
    }
}
