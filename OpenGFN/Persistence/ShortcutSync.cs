using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using OpenGFN.Core;

namespace OpenGFN.Persistence
{
    /// <summary>
    /// Syncs Desktop .lnk and .url shortcuts to persistent storage using a .bak suffix
    /// (e.g., App.lnk.bak) so GeForce NOW persistent storage filters do not strip .lnk files.
    /// </summary>
    internal sealed class ShortcutSync : IDisposable
    {
        private readonly string _desktopDir;
        private readonly string _storeDir;
        private readonly string _backupDir;
        private FileSystemWatcher _lnkWatcher;
        private FileSystemWatcher _urlWatcher;

        public ShortcutSync(string baseDirectory, string desktopDirectoryOverride = null)
        {
            _desktopDir = desktopDirectoryOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            _storeDir = Path.Combine(baseDirectory, "DesktopShortcuts");
            _backupDir = Path.Combine(baseDirectory, "BackupShortcuts");
            Directory.CreateDirectory(_desktopDir);
            Directory.CreateDirectory(_storeDir);
            Directory.CreateDirectory(_backupDir);
        }

        public string StoreDirectory => _storeDir;
        public string BackupDirectory => _backupDir;

        public void Start()
        {
            MigrateLegacyRawShortcuts();
            RestoreSavedShortcuts();
            SyncDesktopNow();

            _lnkWatcher = CreateWatcher("*.lnk");
            _urlWatcher = CreateWatcher("*.url");

            Logger.Info("Desktop shortcut sync (.bak mode) active.");
        }

        public static string ToBakFileName(string shortcutName)
        {
            if (string.IsNullOrWhiteSpace(shortcutName))
                return null;

            string file = Path.GetFileName(shortcutName);
            if (file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                return file;

            if (IsSupportedShortcutName(file))
                return file + ".bak";

            return null;
        }

        public static string FromBakFileName(string bakPathOrName)
        {
            if (string.IsNullOrWhiteSpace(bakPathOrName))
                return null;

            string file = Path.GetFileName(bakPathOrName);
            if (file.Length <= 4 || !file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
                return null;

            string inner = file.Substring(0, file.Length - 4);
            return IsSupportedShortcutName(inner) ? inner : null;
        }

        public static bool IsSupportedShortcutName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            return fileName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
                   fileName.EndsWith(".url", StringComparison.OrdinalIgnoreCase);
        }

        public void MigrateLegacyRawShortcuts()
        {
            foreach (string raw in Directory.GetFiles(_storeDir))
            {
                string name = Path.GetFileName(raw);
                if (IsSupportedShortcutName(name))
                {
                    string bakPath = Path.Combine(_storeDir, name + ".bak");
                    if (!File.Exists(bakPath))
                        File.Move(raw, bakPath);
                    else
                        File.Delete(raw);
                }
            }
        }

        public void RestoreSavedShortcuts()
        {
            foreach (string bakFile in Directory.GetFiles(_storeDir, "*.bak"))
            {
                string liveName = FromBakFileName(bakFile);
                if (liveName == null)
                    continue;

                try
                {
                    string dest = Path.Combine(_desktopDir, liveName);
                    if (!File.Exists(dest))
                        File.Copy(bakFile, dest, overwrite: false);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Could not restore shortcut {bakFile}: {ex.Message}");
                }
            }
        }

        public void SyncDesktopNow()
        {
            var onDesktop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in EnumerateDesktopShortcuts())
            {
                string name = Path.GetFileName(file);
                onDesktop.Add(name);

                string bakName = ToBakFileName(name);
                if (bakName == null)
                    continue;

                string storePath = Path.Combine(_storeDir, bakName);
                CopyIfDifferent(file, storePath);
            }

            foreach (string bakFile in Directory.GetFiles(_storeDir, "*.bak"))
            {
                string liveName = FromBakFileName(bakFile);
                if (liveName == null || onDesktop.Contains(liveName))
                    continue;

                ArchiveRemovedShortcut(liveName);
            }
        }

        private IEnumerable<string> EnumerateDesktopShortcuts()
        {
            if (!Directory.Exists(_desktopDir))
                return Enumerable.Empty<string>();

            return Directory.GetFiles(_desktopDir, "*.lnk")
                .Concat(Directory.GetFiles(_desktopDir, "*.url"));
        }

        private FileSystemWatcher CreateWatcher(string filter)
        {
            var watcher = new FileSystemWatcher(_desktopDir, filter)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            watcher.Created += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Renamed += OnRenamed;
            watcher.Deleted += OnDeleted;
            return watcher;
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            Thread.Sleep(120);
            try
            {
                string bakName = ToBakFileName(e.Name);
                if (bakName != null && File.Exists(e.FullPath))
                {
                    CopyIfDifferent(e.FullPath, Path.Combine(_storeDir, bakName));
                }
            }
            catch
            {
                // Ignore transient file locks.
            }
        }

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            try
            {
                ArchiveRemovedShortcut(e.OldName);
                string newBak = ToBakFileName(e.Name);
                if (newBak != null && File.Exists(e.FullPath))
                {
                    CopyIfDifferent(e.FullPath, Path.Combine(_storeDir, newBak));
                }
            }
            catch
            {
                // Ignore transient file locks.
            }
        }

        private void OnDeleted(object sender, FileSystemEventArgs e)
        {
            try
            {
                ArchiveRemovedShortcut(e.Name);
            }
            catch
            {
                // Ignore transient file locks.
            }
        }

        private void ArchiveRemovedShortcut(string shortcutName)
        {
            string bakName = ToBakFileName(shortcutName);
            if (bakName == null)
                return;

            string oldStore = Path.Combine(_storeDir, bakName);
            if (!File.Exists(oldStore))
                return;

            string backupPath = Path.Combine(_backupDir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{bakName}");
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(oldStore, backupPath);
        }

        private static void CopyIfDifferent(string sourcePath, string destPath)
        {
            byte[] srcBytes = File.ReadAllBytes(sourcePath);
            if (File.Exists(destPath))
            {
                byte[] dstBytes = File.ReadAllBytes(destPath);
                if (srcBytes.SequenceEqual(dstBytes))
                    return;
            }

            File.WriteAllBytes(destPath, srcBytes);
        }

        public void Dispose()
        {
            DisposeWatcher(ref _lnkWatcher);
            DisposeWatcher(ref _urlWatcher);
        }

        private static void DisposeWatcher(ref FileSystemWatcher watcher)
        {
            if (watcher != null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                watcher = null;
            }
        }
    }
}
