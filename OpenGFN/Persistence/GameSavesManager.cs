using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Installers;
using OpenGFN.Steam;

namespace OpenGFN.Persistence
{
    /// <summary>
    /// Redirects non-persisted Windows/Steam save directories to I:\Apps\OpenGFN\Game Saves
    /// via NTFS directory junctions (mklink /J) so game saves survive across GeForce NOW sessions.
    /// </summary>
    internal static class GameSavesManager
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        public static async Task SetupGameSavesAsync(string baseDirectory, string manifestUrl)
        {
            string savesRoot = Path.Combine(baseDirectory, "Game Saves");
            Directory.CreateDirectory(savesRoot);

            RemoveDxCacheBloat(savesRoot);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            List<string> paths = await LoadSavePathsAsync(manifestUrl);
            foreach (string targetDir in paths)
            {
                if (string.IsNullOrWhiteSpace(targetDir))
                    continue;

                try
                {
                    string folderName = Path.GetFileName(targetDir.TrimEnd('\\', '/'));
                    if (string.IsNullOrEmpty(folderName))
                        continue;

                    string persistedDir = Path.Combine(savesRoot, folderName);
                    Directory.CreateDirectory(persistedDir);

                    PersistExistingContentsIfNotJunction(targetDir, persistedDir);

                    string parent = Path.GetDirectoryName(targetDir);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    if (targetDir.IndexOf(@"C:\Users\Public\Documents", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        await ReleaseNvContainerPublicDocsLockAsync();
                    }

                    CreateDirectoryJunction(targetDir, persistedDir);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Could not link save path '{targetDir}': {ex.Message}");
                }
            }

            Logger.Success("Game Save directory junctions configured.");
        }

        public static void RemoveDxCacheBloat(string savesRoot)
        {
            string dxCache = Path.Combine(savesRoot, "DXCache");
            if (!Directory.Exists(dxCache))
                return;

            try
            {
                Directory.Delete(dxCache, recursive: true);
                Logger.Info("Removed Game Saves\\DXCache.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not remove DXCache: {ex.Message}");
            }
        }

        public static void PersistExistingContentsIfNotJunction(string sourceDir, string persistedDir)
        {
            if (!Directory.Exists(sourceDir))
                return;

            FileAttributes attrs = File.GetAttributes(sourceDir);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return;

            Directory.CreateDirectory(persistedDir);
            string normalizedSource = sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                string relative = file.Substring(normalizedSource.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dest = Path.Combine(persistedDir, relative);
                string destParent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                if (!File.Exists(dest))
                    File.Copy(file, dest);
            }
        }

        private static void CreateDirectoryJunction(string linkPath, string targetPath)
        {
            if (Directory.Exists(linkPath))
            {
                FileAttributes attrs = File.GetAttributes(linkPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    return; // Already a junction.
            }

            RunHiddenCmd($"/c rmdir /s /q \"{linkPath}\"");
            RunHiddenCmd($"/c mklink /J \"{linkPath}\" \"{targetPath}\"");
        }

        private static async Task ReleaseNvContainerPublicDocsLockAsync()
        {
            foreach (Process proc in Process.GetProcessesByName("NVDisplay.Container"))
            {
                try
                {
                    uint targetPid = (uint)proc.Id;
                    NativeMethods.EnumWindows((hWnd, lp) =>
                    {
                        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                        if (pid == targetPid)
                        {
                            var sb = new StringBuilder(256);
                            NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
                            if (sb.ToString().StartsWith("NvContainerWindowClass", StringComparison.OrdinalIgnoreCase))
                                NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        }
                        return true;
                    }, IntPtr.Zero);
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            await Task.Delay(150);
        }

        private static async Task<List<string>> LoadSavePathsAsync(string manifestUrl)
        {
            if (!DefaultManifests.IsUnconfiguredPlaceholderUrl(manifestUrl))
            {
                try
                {
                    string json = await Http.GetStringAsync(manifestUrl);
                    using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(GameSavesConfig));
                        var cfg = (GameSavesConfig)serializer.ReadObject(ms);
                        if (cfg?.Paths != null && cfg.Paths.Count > 0)
                            return cfg.Paths;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Using built-in GameSaves paths ({ex.Message}).");
                }
            }

            return DefaultManifests.GetDefaultGameSavePaths();
        }

        private static void RunHiddenCmd(string args)
        {
            using (Process p = SteamDetach.StartClean(new ProcessStartInfo("cmd.exe", args)
            {
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            }))
            {
                p?.WaitForExit(5000);
            }
        }
    }
}
