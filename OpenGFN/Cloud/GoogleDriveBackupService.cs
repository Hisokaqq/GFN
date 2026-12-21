using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;

namespace OpenGFN.Cloud
{
    [DataContract]
    internal sealed class DriveSyncStateEntry
    {
        [DataMember(Name = "target")]
        public string Target { get; set; }

        [DataMember(Name = "fingerprint")]
        public string Fingerprint { get; set; }

        [DataMember(Name = "last_uploaded_utc")]
        public string LastUploadedUtc { get; set; }
    }

    [DataContract]
    internal sealed class DriveSyncStateStore
    {
        [DataMember(Name = "entries")]
        public List<DriveSyncStateEntry> Entries { get; set; } = new List<DriveSyncStateEntry>();

        [DataMember(Name = "last_backup_utc")]
        public string LastBackupUtc { get; set; } = string.Empty;
    }

    internal sealed class BackupRunResult
    {
        public int UploadedTargets { get; set; }
        public int SkippedTargets { get; set; }
        public int PrunedSnapshots { get; set; }
        public long TotalUploadedBytes { get; set; }
        public List<string> UploadedNames { get; } = new List<string>();
    }

    internal sealed class RestoreRunResult
    {
        public int RestoredFiles { get; set; }
        public int SkippedFiles { get; set; }
        public int RestoredTargets { get; set; }
    }

    internal sealed class BackupFileSpec
    {
        public string SourcePath { get; set; }
        public string ArchiveRelativePath { get; set; }
    }

    internal sealed class CustomFolderTarget
    {
        public string ConfiguredPath { get; set; }
        public string ExpandedPath { get; set; }
        public string DriveFolderName { get; set; }
        public List<BackupFileSpec> Files { get; set; } = new List<BackupFileSpec>();
    }

    /// <summary>
    /// Handles incremental zipping, change detection, rolling snapshot versioning (latest.zip + last 3-5
    /// timestamped backups), background 5-minute sync, shutdown flush, and boot/manual restore via Google Drive.
    /// Strictly skips PortableApps\ and credential files.
    /// </summary>
    internal static class GoogleDriveBackupService
    {
        public const string RootDriveFolderName = "GFNUnchainedBackups";
        public const string ProfileFolderName = "Profile";
        public const string GameSavesFolderName = "GameSaves";
        public const string CustomFoldersName = "CustomFolders";
        public const string LatestZipName = "latest.zip";
        public const string TimestampedPrefix = "backup-";
        public const string SyncStateFileName = "gdrive-sync-state.json";

        private static readonly HashSet<string> ExcludedDirectoryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DXCache",
            "D3DSCache",
            "GLCache",
            "NV_Cache",
            "ShaderCache",
            "GrShaderCache",
            "DawnCache",
            "GPUCache",
            "Code Cache",
            "Cache",
            "Cache_Data",
            "htmlcache",
            "Temp",
            "CrashDumps",
            "CryptnetUrlCache",
            "PortableApps",
            "SilentApps",
            "Zxplorer",
            "LocalAI"
        };

        private static readonly HashSet<string> ExcludedSensitiveFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            GoogleDriveAuth.AuthFileName,
            "wincred-backup.json"
        };

        private static readonly SemaphoreSlim SyncLock = new SemaphoreSlim(1, 1);

        public static int ClampSnapshotRetention(int requested)
        {
            if (requested < 3) return 3;
            if (requested > 5) return 5;
            return requested;
        }

        /// <summary>
        /// Collects core GFN Unchained config, registry exports, and .bak shortcuts while
        /// strictly excluding PortableApps\, SilentApps\, Zxplorer\, Logs\, and auth files.
        /// </summary>
        public static List<BackupFileSpec> CollectProfileFiles(string baseDirectory)
        {
            var results = new List<BackupFileSpec>();
            if (string.IsNullOrWhiteSpace(baseDirectory) || !Directory.Exists(baseDirectory))
                return results;

            string[] rootConfigFiles = { "settings.json", "custom-apps.json", "StartupBatch.bat", "aria2.conf" };
            foreach (string fileName in rootConfigFiles)
            {
                string full = Path.Combine(baseDirectory, fileName);
                if (File.Exists(full))
                {
                    results.Add(new BackupFileSpec
                    {
                        SourcePath = full,
                        ArchiveRelativePath = fileName
                    });
                }
            }

            // Root-level *.lnk.bak / *.url.bak if any
            try
            {
                foreach (string file in Directory.GetFiles(baseDirectory))
                {
                    string name = Path.GetFileName(file);
                    if (IsBackupShortcutFile(name))
                    {
                        results.Add(new BackupFileSpec
                        {
                            SourcePath = file,
                            ArchiveRelativePath = name
                        });
                    }
                }
            }
            catch { }

            // Registry\*.reg, RegistryBackups\*.reg, CustomRegistry\*.reg
            string[] regDirs = { "Registry", "RegistryBackups", "CustomRegistry" };
            foreach (string sub in regDirs)
            {
                AddMatchingFiles(baseDirectory, sub, f => f.EndsWith(".reg", StringComparison.OrdinalIgnoreCase), results);
            }

            // DesktopShortcuts\*.lnk.bak / *.url.bak and BackupShortcuts\*.lnk.bak / *.url.bak
            string[] shortcutDirs = { "DesktopShortcuts", "BackupShortcuts" };
            foreach (string sub in shortcutDirs)
            {
                AddMatchingFiles(baseDirectory, sub, IsBackupShortcutFile, results);
            }

            return results
                .OrderBy(r => r.ArchiveRelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Enumerates per-game save directories under Game Saves\ (skipping DXCache and reparse loops).
        /// </summary>
        public static Dictionary<string, List<BackupFileSpec>> CollectGameSaveTargets(string baseDirectory)
        {
            var targets = new Dictionary<string, List<BackupFileSpec>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return targets;

            string savesRoot = Path.Combine(baseDirectory, "Game Saves");
            if (!Directory.Exists(savesRoot))
                return targets;

            try
            {
                foreach (string subDir in Directory.GetDirectories(savesRoot))
                {
                    string folderName = Path.GetFileName(subDir);
                    if (string.IsNullOrWhiteSpace(folderName) ||
                        folderName.Equals("DXCache", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    List<BackupFileSpec> files = CollectDirectoryTree(subDir);
                    if (files.Count > 0)
                        targets[folderName] = files;
                }

                // Loose files directly under Game Saves\
                var rootFiles = new List<BackupFileSpec>();
                foreach (string file in Directory.GetFiles(savesRoot))
                {
                    rootFiles.Add(new BackupFileSpec
                    {
                        SourcePath = file,
                        ArchiveRelativePath = Path.GetFileName(file)
                    });
                }
                if (rootFiles.Count > 0)
                    targets["_Root"] = rootFiles.OrderBy(f => f.ArchiveRelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                Logger.Warn($"Game Saves scan warning: {ex.Message}");
            }

            return targets;
        }

        public static string NormalizeConfiguredFolderPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return string.Empty;

            string trimmed = rawPath.Trim().Trim('"').Trim();
            if (trimmed.Length == 0)
                return string.Empty;

            // Preserve drive root like "C:\" or "/" so validation catches it properly.
            if (trimmed == "/" || trimmed == "\\")
                return trimmed;
            if (trimmed.Length == 3 && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/'))
                return trimmed;

            return trimmed.TrimEnd('\\', '/');
        }

        public static string ExpandFolderPath(string rawPath)
        {
            string normalized = NormalizeConfiguredFolderPath(rawPath);
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            string expanded = Environment.ExpandEnvironmentVariables(normalized);
            if (expanded.Length == 3 && expanded[1] == ':' && (expanded[2] == '\\' || expanded[2] == '/'))
                return expanded;

            return expanded.TrimEnd('\\', '/');
        }

        public static bool TryValidateCustomFolderPath(
            string rawPath,
            string baseDirectory,
            out string normalizedPath,
            out string error)
        {
            normalizedPath = NormalizeConfiguredFolderPath(rawPath);
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                error = "Please enter or select a folder path.";
                return false;
            }

            string expanded = ExpandFolderPath(normalizedPath);
            if (string.IsNullOrWhiteSpace(expanded))
            {
                error = "Folder path is empty after expanding environment variables.";
                return false;
            }

            if (expanded == "/" ||
                expanded == "\\" ||
                (expanded.Length >= 2 && expanded.Length <= 3 && expanded[1] == ':' &&
                 (expanded.Length == 2 || expanded[2] == '\\' || expanded[2] == '/')))
            {
                error = "Cannot back up an entire drive root. Choose a specific save subfolder.";
                return false;
            }

            string canonical = expanded.Replace('/', '\\').TrimEnd('\\');
            string[] blockedSystemRoots =
            {
                @"C:\Windows",
                @"C:\Program Files",
                @"C:\Program Files (x86)",
                @"C:\ProgramData",
                @"C:\Users"
            };
            foreach (string blocked in blockedSystemRoots)
            {
                if (canonical.Equals(blocked, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Cannot back up '{blocked}' directly. Pick a specific subfolder inside it.";
                    return false;
                }
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string userProfileCanonical = userProfile.Replace('/', '\\').TrimEnd('\\');
                if (canonical.Equals(userProfileCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Cannot back up the entire user profile root. Pick specific subfolders (e.g. Documents or Saved Games).";
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                string baseCanonical = baseDirectory.Replace('/', '\\').TrimEnd('\\');
                if (canonical.Equals(baseCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    error = "GFN Unchained workspace configs and Game Saves are already backed up automatically.";
                    return false;
                }

                string[] blockedWorkspaceSubs = { "PortableApps", "SilentApps", "Zxplorer", "Logs", "Game Saves" };
                foreach (string sub in blockedWorkspaceSubs)
                {
                    string blockedSub = baseCanonical + "\\" + sub;
                    if (canonical.Equals(blockedSub, StringComparison.OrdinalIgnoreCase) ||
                        canonical.StartsWith(blockedSub + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        error = sub.Equals("Game Saves", StringComparison.OrdinalIgnoreCase)
                            ? "Game Saves\\ is already backed up automatically."
                            : $"{sub}\\ is excluded from cloud backups to keep sync fast and small.";
                        return false;
                    }
                }
            }

            return true;
        }

        public static string GetCustomFolderDriveName(string configuredPath)
        {
            string normalized = NormalizeConfiguredFolderPath(configuredPath);
            string hashInput = normalized.Replace('/', '\\').ToLowerInvariant();

            string hash6;
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(hashInput));
                var hex = new StringBuilder(6);
                for (int i = 0; i < 3; i++)
                    hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                hash6 = hex.ToString();
            }

            string[] rawParts = normalized.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var cleanParts = new List<string>();
            foreach (string part in rawParts)
            {
                string p = part.Trim('%');
                if (string.IsNullOrWhiteSpace(p))
                    continue;
                if (p.Length == 2 && p[1] == ':')
                    continue;
                if (p.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase))
                    continue;
                cleanParts.Add(SanitizeDriveSegment(p));
            }

            string label;
            if (cleanParts.Count >= 2)
                label = cleanParts[cleanParts.Count - 2] + "_" + cleanParts[cleanParts.Count - 1];
            else if (cleanParts.Count == 1)
                label = cleanParts[0];
            else
                label = "Folder";

            if (label.Length > 48)
                label = label.Substring(label.Length - 48).TrimStart('_', ' ', '.');
            if (string.IsNullOrWhiteSpace(label))
                label = "Folder";

            return $"{label}_{hash6}";
        }

        private static string SanitizeDriveSegment(string segment)
        {
            var sb = new StringBuilder(segment.Length);
            foreach (char c in segment)
            {
                if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Enumerates user-configured extra folders (such as C:\ save directories) that exist on disk.
        /// </summary>
        public static List<CustomFolderTarget> CollectCustomFolderTargets(
            string baseDirectory,
            IEnumerable<string> configuredFolders)
        {
            var results = new List<CustomFolderTarget>();
            if (configuredFolders == null)
                return results;

            var seenExpanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDriveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawPath in configuredFolders)
            {
                if (!TryValidateCustomFolderPath(rawPath, baseDirectory, out string normalized, out _))
                    continue;

                string expanded = ExpandFolderPath(normalized);
                if (string.IsNullOrWhiteSpace(expanded) || !Directory.Exists(expanded))
                    continue;

                if (!seenExpanded.Add(expanded))
                    continue;

                string driveName = GetCustomFolderDriveName(normalized);
                if (!seenDriveNames.Add(driveName))
                    continue;

                try
                {
                    List<BackupFileSpec> files = CollectDirectoryTree(expanded);
                    if (files.Count > 0)
                    {
                        results.Add(new CustomFolderTarget
                        {
                            ConfiguredPath = normalized,
                            ExpandedPath = expanded,
                            DriveFolderName = driveName,
                            Files = files
                        });
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Custom backup folder scan warning ({normalized}): {ex.Message}");
                }
            }

            return results;
        }

        public static string ComputeFilesFingerprint(IEnumerable<BackupFileSpec> files)
        {
            if (files == null)
                return string.Empty;

            var sb = new StringBuilder();
            foreach (BackupFileSpec spec in files.OrderBy(f => f.ArchiveRelativePath, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var fi = new FileInfo(spec.SourcePath);
                    if (!fi.Exists)
                        continue;

                    sb.Append(spec.ArchiveRelativePath.ToLowerInvariant())
                      .Append('|')
                      .Append(fi.Length)
                      .Append('|')
                      .Append(fi.LastWriteTimeUtc.Ticks)
                      .Append('\n');
                }
                catch { }
            }

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return hex.ToString();
            }
        }

        public static byte[] CreateZipBytes(IEnumerable<BackupFileSpec> files)
        {
            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (BackupFileSpec spec in files)
                    {
                        if (!File.Exists(spec.SourcePath))
                            continue;

                        try
                        {
                            string entryName = spec.ArchiveRelativePath.Replace('\\', '/');
                            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                            DateTime mtime = File.GetLastWriteTimeUtc(spec.SourcePath);
                            if (mtime.Year >= 1980 && mtime.Year <= 2107)
                                entry.LastWriteTime = new DateTimeOffset(mtime, TimeSpan.Zero);

                            using (var src = new FileStream(
                                spec.SourcePath,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete))
                            using (Stream dst = entry.Open())
                            {
                                src.CopyTo(dst);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"Skipped locked/unreadable file during backup ({spec.ArchiveRelativePath}): {ex.Message}");
                        }
                    }
                }

                return ms.ToArray();
            }
        }

        public static (int Restored, int Skipped) ExtractZipSafely(
            byte[] zipBytes,
            string destinationRoot,
            bool onlyIfMissingOrOlder)
        {
            if (zipBytes == null || zipBytes.Length == 0)
                return (0, 0);

            Directory.CreateDirectory(destinationRoot);
            string fullRoot = Path.GetFullPath(destinationRoot);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullRoot += Path.DirectorySeparatorChar;

            int restored = 0;
            int skipped = 0;

            using (var ms = new MemoryStream(zipBytes))
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue; // Directory entry

                    string normalizedRel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    if (ShouldBlockRestorePath(normalizedRel))
                    {
                        skipped++;
                        continue;
                    }

                    string destPath = Path.GetFullPath(Path.Combine(destinationRoot, normalizedRel));
                    if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped++;
                        continue; // Zip-Slip protection
                    }

                    DateTime remoteUtc = entry.LastWriteTime.UtcDateTime;
                    if (onlyIfMissingOrOlder && File.Exists(destPath))
                    {
                        DateTime localUtc = File.GetLastWriteTimeUtc(destPath);
                        if (remoteUtc <= localUtc.AddSeconds(2))
                        {
                            skipped++;
                            continue;
                        }
                    }

                    string parent = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    string tempPath = destPath + ".gdrive.tmp";
                    try
                    {
                        using (Stream src = entry.Open())
                        using (FileStream dst = File.Create(tempPath))
                        {
                            src.CopyTo(dst);
                        }

                        if (File.Exists(destPath))
                            File.Delete(destPath);
                        File.Move(tempPath, destPath);

                        if (remoteUtc.Year >= 1980 && remoteUtc.Year <= 2107)
                        {
                            try { File.SetLastWriteTimeUtc(destPath, remoteUtc); } catch { }
                        }

                        restored++;
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                        Logger.Warn($"Could not restore '{normalizedRel}': {ex.Message}");
                        skipped++;
                    }
                }
            }

            return (restored, skipped);
        }

        /// <summary>
        /// Uploads rolling snapshots (latest.zip + timestamped backup-yyyyMMdd-HHmmss.zip) for the
        /// core profile, each Game Saves\ subfolder, and user-configured extra folders (e.g. C:\ saves).
        /// When force is false, only changed targets upload.
        /// </summary>
        public static async Task<BackupRunResult> BackupAsync(
            string baseDirectory,
            bool force,
            CancellationToken cancellationToken,
            int? snapshotsToKeepOverride = null,
            GoogleDriveClient driveClient = null,
            string tokenEndpoint = GoogleDriveAuth.DefaultTokenEndpoint,
            HttpClient authHttpClient = null,
            IEnumerable<string> extraFoldersOverride = null)
        {
            var result = new BackupRunResult();
            if (!GoogleDriveAuth.IsConnected(baseDirectory))
                return result;

            await SyncLock.WaitAsync(cancellationToken);
            try
            {
                string accessToken = await GoogleDriveAuth.GetValidAccessTokenAsync(
                    baseDirectory, cancellationToken, tokenEndpoint, authHttpClient);

                GoogleDriveClient client = driveClient ?? new GoogleDriveClient();
                int keepCount = ClampSnapshotRetention(snapshotsToKeepOverride ?? Settings.Current.GoogleDriveSnapshotsToKeep);
                IEnumerable<string> extraFolders = extraFoldersOverride ?? Settings.Current.GoogleDriveExtraFolders;

                DriveSyncStateStore state = LoadSyncState(baseDirectory);
                var stateMap = state.Entries
                    .Where(e => e != null && !string.IsNullOrEmpty(e.Target))
                    .GroupBy(e => e.Target, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                string rootFolderId = await client.EnsureFolderAsync(accessToken, RootDriveFolderName, null, cancellationToken);
                string profileFolderId = await client.EnsureFolderAsync(accessToken, ProfileFolderName, rootFolderId, cancellationToken);
                string gameSavesRootId = await client.EnsureFolderAsync(accessToken, GameSavesFolderName, rootFolderId, cancellationToken);

                // 1. Core profile (settings, custom-apps, StartupBatch, Registry *.reg, *.lnk.bak)
                List<BackupFileSpec> profileFiles = CollectProfileFiles(baseDirectory);
                if (profileFiles.Count > 0)
                {
                    await BackupTargetAsync(
                        client, accessToken, profileFolderId, "_Profile", profileFiles,
                        stateMap, force, keepCount, result, cancellationToken);
                }

                // 2. Per-game save folders under Game Saves\
                Dictionary<string, List<BackupFileSpec>> gameTargets = CollectGameSaveTargets(baseDirectory);
                foreach (KeyValuePair<string, List<BackupFileSpec>> kv in gameTargets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string gameFolderId = await client.EnsureFolderAsync(accessToken, kv.Key, gameSavesRootId, cancellationToken);
                    await BackupTargetAsync(
                        client, accessToken, gameFolderId, $"GameSaves/{kv.Key}", kv.Value,
                        stateMap, force, keepCount, result, cancellationToken);
                }

                // 3. User-configured extra folders (C:\ save folders & custom paths)
                List<CustomFolderTarget> customTargets = CollectCustomFolderTargets(baseDirectory, extraFolders);
                if (customTargets.Count > 0)
                {
                    string customRootId = await client.EnsureFolderAsync(accessToken, CustomFoldersName, rootFolderId, cancellationToken);
                    foreach (CustomFolderTarget target in customTargets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string customFolderId = await client.EnsureFolderAsync(accessToken, target.DriveFolderName, customRootId, cancellationToken);
                        await BackupTargetAsync(
                            client, accessToken, customFolderId, $"CustomFolders/{target.DriveFolderName}", target.Files,
                            stateMap, force, keepCount, result, cancellationToken);
                    }
                }

                state.Entries = stateMap.Values.OrderBy(e => e.Target, StringComparer.OrdinalIgnoreCase).ToList();
                if (result.UploadedTargets > 0)
                    state.LastBackupUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                SaveSyncState(baseDirectory, state);

                if (result.UploadedTargets > 0)
                {
                    Logger.Success(
                        $"Google Drive backup uploaded {result.UploadedTargets} target(s) " +
                        $"({BootProfiler.FormatSizeWithGb(result.TotalUploadedBytes)}, skipped {result.SkippedTargets} unchanged, pruned {result.PrunedSnapshots} old snapshot(s)).");
                }
                else
                {
                    Logger.Info($"Google Drive backup check: all {result.SkippedTargets} target(s) up to date.");
                }

                return result;
            }
            finally
            {
                SyncLock.Release();
            }
        }

        /// <summary>
        /// Downloads latest.zip snapshots from Google Drive for Profile, GameSaves\<Game>, and
        /// configured CustomFolders. When onlyIfMissingOrOlder is true (boot restore), preserves newer local files.
        /// </summary>
        public static async Task<RestoreRunResult> RestoreAsync(
            string baseDirectory,
            bool onlyIfMissingOrOlder,
            CancellationToken cancellationToken,
            GoogleDriveClient driveClient = null,
            string tokenEndpoint = GoogleDriveAuth.DefaultTokenEndpoint,
            HttpClient authHttpClient = null,
            IEnumerable<string> extraFoldersOverride = null)
        {
            var result = new RestoreRunResult();
            if (!GoogleDriveAuth.IsConnected(baseDirectory))
                return result;

            await SyncLock.WaitAsync(cancellationToken);
            try
            {
                string accessToken = await GoogleDriveAuth.GetValidAccessTokenAsync(
                    baseDirectory, cancellationToken, tokenEndpoint, authHttpClient);

                GoogleDriveClient client = driveClient ?? new GoogleDriveClient();
                string rootFolderId = await client.EnsureFolderAsync(accessToken, RootDriveFolderName, null, cancellationToken);

                // 1. Restore Profile/latest.zip -> workspace root
                string profileFolderId = await client.EnsureFolderAsync(accessToken, ProfileFolderName, rootFolderId, cancellationToken);
                List<DriveFileItem> profileRemoteFiles = await client.ListFilesInFolderAsync(accessToken, profileFolderId, foldersOnly: false, cancellationToken);
                DriveFileItem profileLatest = FindLatestSnapshotFile(profileRemoteFiles);
                if (profileLatest != null)
                {
                    byte[] zipBytes = await client.DownloadFileAsync(accessToken, profileLatest.Id, cancellationToken);
                    (int restored, int skipped) = ExtractZipSafely(zipBytes, baseDirectory, onlyIfMissingOrOlder);
                    result.RestoredFiles += restored;
                    result.SkippedFiles += skipped;
                    if (restored > 0)
                    {
                        result.RestoredTargets++;
                        if (extraFoldersOverride == null)
                            Settings.Load(baseDirectory);
                    }
                }

                // 2. Restore each GameSaves\<GameName>\latest.zip -> Game Saves\<GameName>
                string gameSavesRootId = await client.EnsureFolderAsync(accessToken, GameSavesFolderName, rootFolderId, cancellationToken);
                List<DriveFileItem> gameFolders = await client.ListFilesInFolderAsync(accessToken, gameSavesRootId, foldersOnly: true, cancellationToken);
                string localSavesRoot = Path.Combine(baseDirectory, "Game Saves");

                foreach (DriveFileItem gameFolder in gameFolders)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(gameFolder.Name) ||
                        gameFolder.Name.IndexOf("..", StringComparison.Ordinal) >= 0)
                    {
                        continue;
                    }

                    List<DriveFileItem> gameFiles = await client.ListFilesInFolderAsync(accessToken, gameFolder.Id, foldersOnly: false, cancellationToken);
                    DriveFileItem latestZip = FindLatestSnapshotFile(gameFiles);
                    if (latestZip == null)
                        continue;

                    byte[] zipBytes = await client.DownloadFileAsync(accessToken, latestZip.Id, cancellationToken);
                    string targetDir = gameFolder.Name.Equals("_Root", StringComparison.OrdinalIgnoreCase)
                        ? localSavesRoot
                        : Path.Combine(localSavesRoot, gameFolder.Name);

                    (int restored, int skipped) = ExtractZipSafely(zipBytes, targetDir, onlyIfMissingOrOlder);
                    result.RestoredFiles += restored;
                    result.SkippedFiles += skipped;
                    if (restored > 0)
                        result.RestoredTargets++;
                }

                // 3. Restore configured CustomFolders\<DriveFolderName>\latest.zip -> original local path
                IEnumerable<string> extraFolders = extraFoldersOverride ?? Settings.Current.GoogleDriveExtraFolders;
                var customFolderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (extraFolders != null)
                {
                    foreach (string rawPath in extraFolders)
                    {
                        if (!TryValidateCustomFolderPath(rawPath, baseDirectory, out string normalized, out _))
                            continue;
                        string expanded = ExpandFolderPath(normalized);
                        if (string.IsNullOrWhiteSpace(expanded))
                            continue;
                        string driveName = GetCustomFolderDriveName(normalized);
                        if (!customFolderMap.ContainsKey(driveName))
                            customFolderMap[driveName] = expanded;
                    }
                }

                if (customFolderMap.Count > 0)
                {
                    List<DriveFileItem> rootChildren = await client.ListFilesInFolderAsync(accessToken, rootFolderId, foldersOnly: true, cancellationToken);
                    DriveFileItem customRoot = rootChildren.FirstOrDefault(
                        f => string.Equals(f.Name, CustomFoldersName, StringComparison.OrdinalIgnoreCase));

                    if (customRoot != null)
                    {
                        List<DriveFileItem> remoteCustomFolders = await client.ListFilesInFolderAsync(accessToken, customRoot.Id, foldersOnly: true, cancellationToken);
                        foreach (DriveFileItem remoteFolder in remoteCustomFolders)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (string.IsNullOrWhiteSpace(remoteFolder.Name) ||
                                !customFolderMap.TryGetValue(remoteFolder.Name, out string localDestDir))
                            {
                                continue;
                            }

                            List<DriveFileItem> remoteFiles = await client.ListFilesInFolderAsync(accessToken, remoteFolder.Id, foldersOnly: false, cancellationToken);
                            DriveFileItem latestZip = FindLatestSnapshotFile(remoteFiles);
                            if (latestZip == null)
                                continue;

                            byte[] zipBytes = await client.DownloadFileAsync(accessToken, latestZip.Id, cancellationToken);
                            (int restored, int skipped) = ExtractZipSafely(zipBytes, localDestDir, onlyIfMissingOrOlder);
                            result.RestoredFiles += restored;
                            result.SkippedFiles += skipped;
                            if (restored > 0)
                                result.RestoredTargets++;
                        }
                    }
                }

                // Refresh local sync fingerprints after restore so we don't immediately re-upload restored files.
                RefreshSyncStateFromDisk(baseDirectory, extraFolders);

                if (result.RestoredFiles > 0)
                {
                    Logger.Success($"Google Drive restore finished: {result.RestoredFiles} file(s) restored across {result.RestoredTargets} target(s) ({result.SkippedFiles} skipped).");
                }
                else
                {
                    Logger.Info($"Google Drive restore check: local files are already up to date ({result.SkippedFiles} checked).");
                }

                return result;
            }
            finally
            {
                SyncLock.Release();
            }
        }

        /// <summary>
        /// Background 5-minute auto-backup loop that zips and uploads only changed folders.
        /// </summary>
        public static async Task RunAutoBackupLoopAsync(string baseDirectory, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                int minutes = Math.Max(1, Settings.Current.GoogleDriveBackupIntervalMinutes);
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(minutes), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!Settings.Current.GoogleDriveAutoBackupEnabled || !GoogleDriveAuth.IsConnected(baseDirectory))
                    continue;

                try
                {
                    await BackupAsync(baseDirectory, force: false, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Google Drive auto-backup failed: {ex.Message}");
                }
            }
        }

        public static string GetLastBackupDisplay(string baseDirectory)
        {
            DriveSyncStateStore state = LoadSyncState(baseDirectory);
            if (DateTime.TryParse(
                state.LastBackupUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime utc))
            {
                return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }

            return "Never";
        }

        private static async Task BackupTargetAsync(
            GoogleDriveClient client,
            string accessToken,
            string driveFolderId,
            string targetKey,
            List<BackupFileSpec> files,
            Dictionary<string, DriveSyncStateEntry> stateMap,
            bool force,
            int keepCount,
            BackupRunResult result,
            CancellationToken cancellationToken)
        {
            string fingerprint = ComputeFilesFingerprint(files);
            if (!force &&
                stateMap.TryGetValue(targetKey, out DriveSyncStateEntry prev) &&
                string.Equals(prev.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                result.SkippedTargets++;
                return;
            }

            byte[] zipBytes = CreateZipBytes(files);
            if (zipBytes.Length == 0)
            {
                result.SkippedTargets++;
                return;
            }

            List<DriveFileItem> existingFiles = await client.ListFilesInFolderAsync(
                accessToken, driveFolderId, foldersOnly: false, cancellationToken);

            // 1. Overwrite latest.zip in-place (or create if first time)
            DriveFileItem existingLatest = existingFiles.FirstOrDefault(
                f => string.Equals(f.Name, LatestZipName, StringComparison.OrdinalIgnoreCase));
            await client.UploadOrUpdateZipAsync(
                accessToken, driveFolderId, LatestZipName, zipBytes, existingLatest?.Id, cancellationToken);

            // 2. Upload timestamped snapshot
            string stampName = $"{TimestampedPrefix}{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip";
            await client.UploadOrUpdateZipAsync(
                accessToken, driveFolderId, stampName, zipBytes, existingFileId: null, cancellationToken);

            // 3. Prune older timestamped backups beyond keepCount (3-5)
            List<DriveFileItem> oldSnapshots = existingFiles
                .Where(f => f.Name != null &&
                            f.Name.StartsWith(TimestampedPrefix, StringComparison.OrdinalIgnoreCase) &&
                            f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(Math.Max(0, keepCount - 1)) // -1 accounts for the new snapshot we just uploaded
                .ToList();

            foreach (DriveFileItem old in oldSnapshots)
            {
                try
                {
                    await client.DeleteFileAsync(accessToken, old.Id, cancellationToken);
                    result.PrunedSnapshots++;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Could not prune old Drive snapshot '{old.Name}': {ex.Message}");
                }
            }

            stateMap[targetKey] = new DriveSyncStateEntry
            {
                Target = targetKey,
                Fingerprint = fingerprint,
                LastUploadedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };

            result.UploadedTargets++;
            result.TotalUploadedBytes += zipBytes.Length;
            result.UploadedNames.Add(targetKey);
        }

        private static DriveFileItem FindLatestSnapshotFile(List<DriveFileItem> files)
        {
            if (files == null || files.Count == 0)
                return null;

            DriveFileItem latest = files.FirstOrDefault(
                f => string.Equals(f.Name, LatestZipName, StringComparison.OrdinalIgnoreCase));
            if (latest != null)
                return latest;

            return files
                .Where(f => f.Name != null && f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private static void RefreshSyncStateFromDisk(string baseDirectory, IEnumerable<string> extraFolders = null)
        {
            try
            {
                DriveSyncStateStore state = LoadSyncState(baseDirectory);
                var map = new Dictionary<string, DriveSyncStateEntry>(StringComparer.OrdinalIgnoreCase);

                List<BackupFileSpec> profileFiles = CollectProfileFiles(baseDirectory);
                if (profileFiles.Count > 0)
                {
                    map["_Profile"] = new DriveSyncStateEntry
                    {
                        Target = "_Profile",
                        Fingerprint = ComputeFilesFingerprint(profileFiles),
                        LastUploadedUtc = state.LastBackupUtc
                    };
                }

                foreach (KeyValuePair<string, List<BackupFileSpec>> kv in CollectGameSaveTargets(baseDirectory))
                {
                    string key = $"GameSaves/{kv.Key}";
                    map[key] = new DriveSyncStateEntry
                    {
                        Target = key,
                        Fingerprint = ComputeFilesFingerprint(kv.Value),
                        LastUploadedUtc = state.LastBackupUtc
                    };
                }

                foreach (CustomFolderTarget custom in CollectCustomFolderTargets(baseDirectory, extraFolders ?? Settings.Current.GoogleDriveExtraFolders))
                {
                    string key = $"CustomFolders/{custom.DriveFolderName}";
                    map[key] = new DriveSyncStateEntry
                    {
                        Target = key,
                        Fingerprint = ComputeFilesFingerprint(custom.Files),
                        LastUploadedUtc = state.LastBackupUtc
                    };
                }

                state.Entries = map.Values.OrderBy(e => e.Target, StringComparer.OrdinalIgnoreCase).ToList();
                SaveSyncState(baseDirectory, state);
            }
            catch { }
        }

        private static void AddMatchingFiles(
            string baseDirectory,
            string relativeSubDir,
            Func<string, bool> fileNamePredicate,
            List<BackupFileSpec> results)
        {
            string dir = Path.Combine(baseDirectory, relativeSubDir);
            if (!Directory.Exists(dir))
                return;

            try
            {
                foreach (string file in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (fileNamePredicate(name))
                    {
                        results.Add(new BackupFileSpec
                        {
                            SourcePath = file,
                            ArchiveRelativePath = Path.Combine(relativeSubDir, name)
                        });
                    }
                }
            }
            catch { }
        }

        private static List<BackupFileSpec> CollectDirectoryTree(string rootDir)
        {
            var files = new List<BackupFileSpec>();
            string normalizedRoot = rootDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var stack = new Stack<string>();
            stack.Push(normalizedRoot);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                try
                {
                    foreach (string file in Directory.GetFiles(current))
                    {
                        string fileName = Path.GetFileName(file);
                        if (ExcludedSensitiveFileNames.Contains(fileName))
                            continue;

                        string rel = file.Substring(normalizedRoot.Length)
                            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        files.Add(new BackupFileSpec
                        {
                            SourcePath = file,
                            ArchiveRelativePath = rel
                        });
                    }

                    foreach (string sub in Directory.GetDirectories(current))
                    {
                        try
                        {
                            string subName = Path.GetFileName(sub);
                            if (ExcludedDirectoryNames.Contains(subName))
                                continue;
                            FileAttributes attrs = File.GetAttributes(sub);
                            if ((attrs & FileAttributes.ReparsePoint) != 0)
                                continue;
                            stack.Push(sub);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return files.OrderBy(f => f.ArchiveRelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsBackupShortcutFile(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            return fileName.EndsWith(".lnk.bak", StringComparison.OrdinalIgnoreCase) ||
                   fileName.EndsWith(".url.bak", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldBlockRestorePath(string normalizedRelativePath)
        {
            if (string.IsNullOrWhiteSpace(normalizedRelativePath))
                return true;

            string fileName = Path.GetFileName(normalizedRelativePath);
            if (ExcludedSensitiveFileNames.Contains(fileName))
                return true;

            if (normalizedRelativePath.StartsWith("PortableApps" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        private static DriveSyncStateStore LoadSyncState(string baseDirectory)
        {
            string path = Path.Combine(baseDirectory, SyncStateFileName);
            if (!File.Exists(path))
                return new DriveSyncStateStore();

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(DriveSyncStateStore));
                    var loaded = (DriveSyncStateStore)serializer.ReadObject(ms) ?? new DriveSyncStateStore();
                    if (loaded.Entries == null)
                        loaded.Entries = new List<DriveSyncStateEntry>();
                    return loaded;
                }
            }
            catch
            {
                return new DriveSyncStateStore();
            }
        }

        private static void SaveSyncState(string baseDirectory, DriveSyncStateStore state)
        {
            try
            {
                Directory.CreateDirectory(baseDirectory);
                string path = Path.Combine(baseDirectory, SyncStateFileName);
                string temp = path + ".tmp";
                using (var ms = new MemoryStream())
                {
                    var serializer = new DataContractJsonSerializer(typeof(DriveSyncStateStore));
                    serializer.WriteObject(ms, state);
                    File.WriteAllBytes(temp, ms.ToArray());
                }
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temp, path);
            }
            catch { }
        }
    }
}
