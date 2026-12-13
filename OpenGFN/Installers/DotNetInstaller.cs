using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;

namespace OpenGFN.Installers
{
    /// <summary>
    /// Installs missing .NET WindowsDesktop & ASP.NET Core shared runtimes into
    /// %LOCALAPPDATA%\Microsoft\dotnet without requiring administrator privileges.
    /// </summary>
    internal static class DotNetInstaller
    {
        private static readonly string[] Channels = { "6.0", "8.0", "9.0", "10.0" };
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        public static async Task EnsureRuntimesInstalledAsync(CancellationToken token)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Settings.Current.InstallDotNetRuntimes)
                return;

            try
            {
                string installDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft",
                    "dotnet");
                Directory.CreateDirectory(installDir);

                string[] pending = Channels.Where(ch => !IsChannelInstalled(ch, installDir)).ToArray();
                if (pending.Length == 0)
                {
                    Logger.Info("All target .NET runtimes are already installed.");
                    return;
                }

                Logger.Info($"Installing missing .NET runtimes ({string.Join(", ", pending)})...");

                var downloads = new List<(string Label, string ZipPath)>();
                foreach (string channel in pending)
                {
                    token.ThrowIfCancellationRequested();
                    string version = await ResolveLatestVersionAsync(channel);
                    if (string.IsNullOrEmpty(version))
                        continue;

                    string winDesktopUrl = $"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{version}/windowsdesktop-runtime-{version}-win-x64.zip";
                    string aspNetUrl = $"https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/{version}/aspnetcore-runtime-{version}-win-x64.zip";

                    string winZip = Path.Combine(installDir, $"windesktop-{channel}.zip");
                    string aspZip = Path.Combine(installDir, $"aspnet-{channel}.zip");

                    if (await TryDownloadAsync(winDesktopUrl, winZip, token) && IsIntactZip(winZip))
                        downloads.Add(($".NET {channel} WindowsDesktop", winZip));

                    if (await TryDownloadAsync(aspNetUrl, aspZip, token) && IsIntactZip(aspZip))
                        downloads.Add(($".NET {channel} ASP.NET", aspZip));
                }

                foreach (var (label, zipPath) in downloads)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        SafeExtractZip(zipPath, installDir);
                        Logger.Info($"Extracted {label}.");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Failed to extract {label}: {ex.Message}");
                    }
                    finally
                    {
                        try { File.Delete(zipPath); } catch { }
                    }
                }

                Logger.Success(".NET runtime setup pass complete.");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warn($".NET runtime installer warning: {ex.Message}");
            }
        }

        public static bool IsChannelInstalled(string channelPrefix, string installDir)
        {
            return HasFramework(installDir, "Microsoft.NETCore.App", channelPrefix) &&
                   HasFramework(installDir, "Microsoft.WindowsDesktop.App", channelPrefix) &&
                   HasFramework(installDir, "Microsoft.AspNetCore.App", channelPrefix);
        }

        private static bool HasFramework(string installDir, string framework, string channelPrefix)
        {
            string dir = Path.Combine(installDir, "shared", framework);
            if (!Directory.Exists(dir))
                return false;

            return Directory.GetDirectories(dir)
                .Any(d => Path.GetFileName(d).StartsWith(channelPrefix, StringComparison.OrdinalIgnoreCase) &&
                          Directory.EnumerateFiles(d, "*.dll").Any());
        }

        private static async Task<string> ResolveLatestVersionAsync(string channel)
        {
            string[] urls =
            {
                $"https://builds.dotnet.microsoft.com/dotnet/Runtime/{channel}/latest.version",
                $"https://dotnetcli.azureedge.net/dotnet/Runtime/{channel}/latest.version"
            };

            foreach (string url in urls)
            {
                try
                {
                    string v = (await Http.GetStringAsync(url)).Trim();
                    if (!string.IsNullOrEmpty(v) && char.IsDigit(v[0]))
                        return v.Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries)[0];
                }
                catch { }
            }

            return null;
        }

        private static async Task<bool> TryDownloadAsync(string url, string dest, CancellationToken token)
        {
            try
            {
                using (HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token))
                {
                    if (!resp.IsSuccessStatusCode)
                        return false;

                    using (Stream input = await resp.Content.ReadAsStreamAsync())
                    using (FileStream output = File.Create(dest))
                    {
                        await input.CopyToAsync(output);
                    }
                }
                return true;
            }
            catch
            {
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                return false;
            }
        }

        public static bool IsIntactZip(string path)
        {
            if (!File.Exists(path))
                return false;

            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(path))
                {
                    return archive.Entries.Count > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SafeExtractZip(string zipPath, string destinationRoot)
        {
            string fullRoot = Path.GetFullPath(destinationRoot);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
                fullRoot += Path.DirectorySeparatorChar;

            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string relative = (entry.FullName ?? string.Empty)
                        .Replace('/', Path.DirectorySeparatorChar)
                        .Replace('\\', Path.DirectorySeparatorChar)
                        .TrimStart(Path.DirectorySeparatorChar);

                    if (string.IsNullOrWhiteSpace(relative))
                        continue;

                    string fullDest = Path.GetFullPath(Path.Combine(fullRoot, relative));
                    if (!fullDest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                        continue; // Guard against ZipSlip path traversal.

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(fullDest);
                        continue;
                    }

                    string parent = Path.GetDirectoryName(fullDest);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    using (Stream src = entry.Open())
                    using (FileStream dst = File.Create(fullDest))
                    {
                        src.CopyTo(dst);
                    }
                }
            }
        }
    }
}
