using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.Persistence
{
    [DataContract]
    internal sealed class PersistedWindowsCredential
    {
        [DataMember(Name = "targetName")]
        public string TargetName { get; set; } = string.Empty;

        [DataMember(Name = "userName")]
        public string UserName { get; set; } = string.Empty;

        [DataMember(Name = "comment")]
        public string Comment { get; set; } = string.Empty;

        [DataMember(Name = "targetAlias")]
        public string TargetAlias { get; set; } = string.Empty;

        [DataMember(Name = "persist")]
        public uint Persist { get; set; } = 2;

        [DataMember(Name = "credentialBlobBase64")]
        public string CredentialBlobBase64 { get; set; } = string.Empty;

        [DataMember(Name = "updatedUtc")]
        public string UpdatedUtc { get; set; } = string.Empty;
    }

    [DataContract]
    internal sealed class PersistedCredentialStore
    {
        [DataMember(Name = "credentials")]
        public List<PersistedWindowsCredential> Credentials { get; set; } = new List<PersistedWindowsCredential>();

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            Credentials = new List<PersistedWindowsCredential>();
        }
    }

    /// <summary>
    /// Provides persistent Antigravity / Gemini support on GeForce NOW:
    /// 1. Redirects %USERPROFILE%\.gemini -> I:\Apps\GFNUnchained\Gemini via NTFS directory junction (mklink /J)
    ///    so conversations, brain artifacts, and CLI settings persist across VMs.
    /// 2. Backs up & restores Windows Credential Manager generic tokens (used by agy.exe for Google OAuth)
    ///    across ephemeral GFN VMs via Advapi32 CredEnumerateW / CredWriteW so login is remembered without re-auth.
    /// 3. Injects optional GEMINI_API_KEY (saved in settings.json on I:\) into the process, HKCU\Environment,
    ///    and ~/.gemini/antigravity-cli/settings.json (modelProvider: "gemini") when configured.
    /// </summary>
    internal static class GeminiPersistenceManager
    {
        public const string GeminiApiKeyEnvVar = "GEMINI_API_KEY";
        public const string CredentialBackupFileName = "wincred-backup.json";

        internal const uint CRED_TYPE_GENERIC = 1;
        internal const uint CRED_PERSIST_LOCAL_MACHINE = 2;
        internal const uint CRED_PERSIST_ENTERPRISE = 3;
        private const int ERROR_NOT_FOUND = 1168;

        private static readonly object CredSyncLock = new object();
        private static string _lastSavedFingerprint = string.Empty;

        private static readonly string[] ExcludedSystemTargetPrefixes =
        {
            "WindowsLive:",
            "MicrosoftAccount:",
            "Virtualapp/",
            "SSO_POP_",
            "LegacyGeneric:target=Microsoft",
            "LegacyGeneric:target=msteams",
            "OneDrive",
            "XboxLive",
            "Windows_Generic_",
            "TERMSRV/",
            "MicrosoftOffice",
            "msteams_"
        };

        [StructLayout(LayoutKind.Sequential)]
        internal struct NATIVE_CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredEnumerateW(string filter, uint flags, out int count, out IntPtr pCredentials);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWriteW(ref NATIVE_CREDENTIAL userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        private static extern void CredFree(IntPtr cred);

        public static string GetPersistedGeminiDir(string baseDirectory)
        {
            return Path.Combine(baseDirectory, "Gemini");
        }

        public static string GetCredentialBackupPath(string baseDirectory)
        {
            return Path.Combine(GetPersistedGeminiDir(baseDirectory), CredentialBackupFileName);
        }

        public static string GetGeminiLinkPath(string userProfileOverride = null)
        {
            string profile = !string.IsNullOrWhiteSpace(userProfileOverride)
                ? userProfileOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (string.IsNullOrWhiteSpace(profile))
                profile = Environment.GetEnvironmentVariable("USERPROFILE");

            if (string.IsNullOrWhiteSpace(profile))
                return null;

            return Path.Combine(profile, ".gemini");
        }

        public static bool IsGeminiJunctionActive(string userProfileOverride = null)
        {
            string linkPath = GetGeminiLinkPath(userProfileOverride);
            if (string.IsNullOrWhiteSpace(linkPath) || !Directory.Exists(linkPath))
                return false;

            try
            {
                FileAttributes attrs = File.GetAttributes(linkPath);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return false;
            }
        }

        public static string FindAntigravityCliExe(string baseDirectory)
        {
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                string portableDirect = Path.Combine(baseDirectory, "PortableApps", "agy.exe");
                if (File.Exists(portableDirect))
                    return portableDirect;

                string portableSub = Path.Combine(baseDirectory, "PortableApps", "Antigravity CLI", "agy.exe");
                if (File.Exists(portableSub))
                    return portableSub;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string defaultBin = Path.Combine(localAppData, "agy", "bin", "agy.exe");
                if (File.Exists(defaultBin))
                    return defaultBin;
            }

            return null;
        }

        /// <summary>
        /// Decides whether a Windows Credential Manager entry should be persisted across GFN VMs.
        /// Captures Antigravity/Gemini/Google/user generic OAuth tokens while skipping Windows/Microsoft system entries.
        /// </summary>
        public static bool ShouldPersistCredential(uint type, string targetName, string userName)
        {
            if (type != CRED_TYPE_GENERIC || string.IsNullOrWhiteSpace(targetName))
                return false;

            foreach (string prefix in ExcludedSystemTargetPrefixes)
            {
                if (targetName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }

        public static PersistedCredentialStore LoadCredentialStore(string baseDirectory)
        {
            string path = GetCredentialBackupPath(baseDirectory);
            if (!File.Exists(path))
                return new PersistedCredentialStore();

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(PersistedCredentialStore));
                    var store = serializer.ReadObject(ms) as PersistedCredentialStore;
                    if (store?.Credentials == null)
                        return new PersistedCredentialStore();
                    return store;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not read {CredentialBackupFileName}: {ex.Message}");
                return new PersistedCredentialStore();
            }
        }

        public static void SaveCredentialStore(string baseDirectory, PersistedCredentialStore store)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) || store == null)
                return;

            string dir = GetPersistedGeminiDir(baseDirectory);
            Directory.CreateDirectory(dir);
            string path = GetCredentialBackupPath(baseDirectory);
            string temp = path + ".tmp";

            using (var ms = new MemoryStream())
            {
                var serializer = new DataContractJsonSerializer(typeof(PersistedCredentialStore));
                serializer.WriteObject(ms, store);
                File.WriteAllBytes(temp, ms.ToArray());
            }

            if (File.Exists(path))
                File.Delete(path);
            File.Move(temp, path);
        }

        public static int GetSavedCredentialCount(string baseDirectory)
        {
            return LoadCredentialStore(baseDirectory).Credentials?.Count ?? 0;
        }

        /// <summary>
        /// Merges freshly read Windows credentials into the persisted list by TargetName (case-insensitive)
        /// without discarding existing entries if a transient read returns a subset.
        /// </summary>
        public static List<PersistedWindowsCredential> MergeCredentials(
            IEnumerable<PersistedWindowsCredential> existing,
            IEnumerable<PersistedWindowsCredential> incoming)
        {
            var map = new Dictionary<string, PersistedWindowsCredential>(StringComparer.OrdinalIgnoreCase);

            if (existing != null)
            {
                foreach (PersistedWindowsCredential item in existing)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.TargetName) && !string.IsNullOrWhiteSpace(item.CredentialBlobBase64))
                        map[item.TargetName] = item;
                }
            }

            if (incoming != null)
            {
                foreach (PersistedWindowsCredential item in incoming)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.TargetName) && !string.IsNullOrWhiteSpace(item.CredentialBlobBase64))
                        map[item.TargetName] = item;
                }
            }

            return map.Values
                .OrderBy(c => c.TargetName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string ComputeCredentialFingerprint(IEnumerable<PersistedWindowsCredential> creds)
        {
            var sb = new StringBuilder();
            if (creds != null)
            {
                foreach (PersistedWindowsCredential c in creds.OrderBy(x => x.TargetName, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append(c.TargetName).Append('|')
                      .Append(c.UserName ?? string.Empty).Append('|')
                      .Append(c.Persist).Append('|')
                      .Append(c.CredentialBlobBase64 ?? string.Empty).Append('\n');
                }
            }

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                return BitConverter.ToString(hash).Replace("-", string.Empty);
            }
        }

        /// <summary>
        /// Restores saved Antigravity/Gemini Windows Credential Manager tokens from I:\Apps\GFNUnchained\Gemini\wincred-backup.json
        /// into the current VM's Windows Credential Manager so agy.exe signs in silently without opening a browser.
        /// </summary>
        public static int RestorePersistedCredentials(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return 0;

            lock (CredSyncLock)
            {
                PersistedCredentialStore store = LoadCredentialStore(baseDirectory);
                if (store.Credentials == null || store.Credentials.Count == 0)
                    return 0;

                int restored = 0;
                var restoredTargets = new List<string>();

                foreach (PersistedWindowsCredential item in store.Credentials)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.TargetName) || string.IsNullOrWhiteSpace(item.CredentialBlobBase64))
                        continue;

                    if (WriteWindowsCredential(item))
                    {
                        restored++;
                        restoredTargets.Add(item.TargetName);
                    }
                }

                _lastSavedFingerprint = ComputeCredentialFingerprint(store.Credentials);

                if (restored > 0)
                {
                    Logger.Success($"Restored {restored} persisted Windows credential(s) for silent sign-in ({string.Join(", ", restoredTargets)}).");
                }

                return restored;
            }
        }

        /// <summary>
        /// Captures current user's Generic credentials from Windows Credential Manager and saves any new/updated
        /// OAuth tokens to I:\Apps\GFNUnchained\Gemini\wincred-backup.json.
        /// </summary>
        public static int BackupPersistedCredentials(string baseDirectory, bool forceLog = false)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory) || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return 0;

            lock (CredSyncLock)
            {
                List<PersistedWindowsCredential> live = EnumeratePersistableWindowsCredentials();
                if (live == null || live.Count == 0)
                    return 0;

                PersistedCredentialStore existing = LoadCredentialStore(baseDirectory);
                List<PersistedWindowsCredential> merged = MergeCredentials(existing.Credentials, live);
                string fp = ComputeCredentialFingerprint(merged);

                if (!forceLog && string.Equals(fp, _lastSavedFingerprint, StringComparison.Ordinal))
                    return merged.Count;

                string existingFp = ComputeCredentialFingerprint(existing.Credentials);
                if (!string.Equals(fp, existingFp, StringComparison.Ordinal) || !File.Exists(GetCredentialBackupPath(baseDirectory)))
                {
                    SaveCredentialStore(baseDirectory, new PersistedCredentialStore { Credentials = merged });
                    Logger.Info($"Persisted {merged.Count} Windows credential(s) for Antigravity/Gemini ({string.Join(", ", merged.Select(c => c.TargetName))}).");
                }

                _lastSavedFingerprint = fp;
                return merged.Count;
            }
        }

        public static async Task RunCredentialSyncLoopAsync(string baseDirectory, CancellationToken token)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                    BackupPersistedCredentials(baseDirectory);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Credential sync pass failed: {ex.Message}");
                }
            }
        }

        private static List<PersistedWindowsCredential> EnumeratePersistableWindowsCredentials()
        {
            IntPtr pCredentials = IntPtr.Zero;
            try
            {
                if (!CredEnumerateW(null, 0, out int count, out pCredentials))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_NOT_FOUND)
                        return new List<PersistedWindowsCredential>();

                    Logger.Warn($"CredEnumerateW failed with Win32 error {err}.");
                    return null;
                }

                var result = new List<PersistedWindowsCredential>();
                string nowIso = DateTime.UtcNow.ToString("O");

                for (int i = 0; i < count; i++)
                {
                    IntPtr credPtr = Marshal.ReadIntPtr(pCredentials, i * IntPtr.Size);
                    if (credPtr == IntPtr.Zero)
                        continue;

                    NATIVE_CREDENTIAL native = Marshal.PtrToStructure<NATIVE_CREDENTIAL>(credPtr);
                    string targetName = native.TargetName != IntPtr.Zero ? Marshal.PtrToStringUni(native.TargetName) : null;
                    string userName = native.UserName != IntPtr.Zero ? Marshal.PtrToStringUni(native.UserName) : null;

                    if (!ShouldPersistCredential(native.Type, targetName, userName))
                        continue;

                    if (native.CredentialBlob == IntPtr.Zero || native.CredentialBlobSize == 0)
                        continue;

                    byte[] blob = new byte[native.CredentialBlobSize];
                    Marshal.Copy(native.CredentialBlob, blob, 0, (int)native.CredentialBlobSize);

                    result.Add(new PersistedWindowsCredential
                    {
                        TargetName = targetName,
                        UserName = userName ?? string.Empty,
                        Comment = native.Comment != IntPtr.Zero ? (Marshal.PtrToStringUni(native.Comment) ?? string.Empty) : string.Empty,
                        TargetAlias = native.TargetAlias != IntPtr.Zero ? (Marshal.PtrToStringUni(native.TargetAlias) ?? string.Empty) : string.Empty,
                        Persist = (native.Persist >= CRED_PERSIST_LOCAL_MACHINE && native.Persist <= CRED_PERSIST_ENTERPRISE)
                            ? native.Persist
                            : CRED_PERSIST_LOCAL_MACHINE,
                        CredentialBlobBase64 = Convert.ToBase64String(blob),
                        UpdatedUtc = nowIso
                    });
                }

                return result;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not enumerate Windows Credential Manager: {ex.Message}");
                return null;
            }
            finally
            {
                if (pCredentials != IntPtr.Zero)
                {
                    try { CredFree(pCredentials); } catch { }
                }
            }
        }

        private static bool WriteWindowsCredential(PersistedWindowsCredential item)
        {
            byte[] blob;
            try
            {
                blob = Convert.FromBase64String(item.CredentialBlobBase64);
            }
            catch
            {
                return false;
            }

            IntPtr targetPtr = IntPtr.Zero;
            IntPtr userPtr = IntPtr.Zero;
            IntPtr commentPtr = IntPtr.Zero;
            IntPtr aliasPtr = IntPtr.Zero;
            IntPtr blobPtr = IntPtr.Zero;

            try
            {
                targetPtr = Marshal.StringToHGlobalUni(item.TargetName);
                if (!string.IsNullOrEmpty(item.UserName))
                    userPtr = Marshal.StringToHGlobalUni(item.UserName);
                if (!string.IsNullOrEmpty(item.Comment))
                    commentPtr = Marshal.StringToHGlobalUni(item.Comment);
                if (!string.IsNullOrEmpty(item.TargetAlias))
                    aliasPtr = Marshal.StringToHGlobalUni(item.TargetAlias);

                if (blob.Length > 0)
                {
                    blobPtr = Marshal.AllocHGlobal(blob.Length);
                    Marshal.Copy(blob, 0, blobPtr, blob.Length);
                }

                var native = new NATIVE_CREDENTIAL
                {
                    Flags = 0,
                    Type = CRED_TYPE_GENERIC,
                    TargetName = targetPtr,
                    Comment = commentPtr,
                    CredentialBlobSize = (uint)blob.Length,
                    CredentialBlob = blobPtr,
                    Persist = (item.Persist >= CRED_PERSIST_LOCAL_MACHINE && item.Persist <= CRED_PERSIST_ENTERPRISE)
                        ? item.Persist
                        : CRED_PERSIST_LOCAL_MACHINE,
                    AttributeCount = 0,
                    Attributes = IntPtr.Zero,
                    TargetAlias = aliasPtr,
                    UserName = userPtr
                };

                if (!CredWriteW(ref native, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    Logger.Warn($"CredWriteW failed for '{item.TargetName}' (Win32 error {err}).");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not restore credential '{item.TargetName}': {ex.Message}");
                return false;
            }
            finally
            {
                if (blobPtr != IntPtr.Zero)
                {
                    if (blob.Length > 0)
                        Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
                    Marshal.FreeHGlobal(blobPtr);
                }
                if (targetPtr != IntPtr.Zero) Marshal.FreeHGlobal(targetPtr);
                if (userPtr != IntPtr.Zero) Marshal.FreeHGlobal(userPtr);
                if (commentPtr != IntPtr.Zero) Marshal.FreeHGlobal(commentPtr);
                if (aliasPtr != IntPtr.Zero) Marshal.FreeHGlobal(aliasPtr);
            }
        }

        /// <summary>
        /// Creates I:\Apps\GFNUnchained\Gemini, preserves any existing non-junction %USERPROFILE%\.gemini
        /// contents into it, and links %USERPROFILE%\.gemini -> persistedDir via mklink /J.
        /// </summary>
        public static bool SetupGeminiJunction(string baseDirectory, string userProfileOverride = null)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return false;

            string persistedDir = GetPersistedGeminiDir(baseDirectory);
            Directory.CreateDirectory(persistedDir);

            string linkPath = GetGeminiLinkPath(userProfileOverride);
            if (string.IsNullOrWhiteSpace(linkPath))
            {
                Logger.Warn("Could not resolve %USERPROFILE% for .gemini junction.");
                return false;
            }

            try
            {
                GameSavesManager.PersistExistingContentsIfNotJunction(linkPath, persistedDir);

                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return true;

                string parent = Path.GetDirectoryName(linkPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                if (Directory.Exists(linkPath))
                {
                    FileAttributes attrs = File.GetAttributes(linkPath);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        Logger.Info($"Gemini persistence junction already active: {linkPath} -> {persistedDir}");
                        return true;
                    }

                    RunHiddenCmd($"/c rmdir /s /q \"{linkPath}\"");
                }

                RunHiddenCmd($"/c mklink /J \"{linkPath}\" \"{persistedDir}\"");

                if (IsGeminiJunctionActive(userProfileOverride))
                {
                    Logger.Success($"Gemini persistence junction active: {linkPath} -> {persistedDir}");
                    return true;
                }

                Logger.Warn($"Gemini junction verification failed for '{linkPath}' -> '{persistedDir}'.");
                return false;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not link Gemini directory '{linkPath}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sets or clears GEMINI_API_KEY in both the current process environment and Windows HKCU\Environment,
        /// broadcasting WM_SETTINGCHANGE so newly opened shells and apps see it immediately.
        /// When an API key is provided and baseDirectory is specified, also ensures
        /// ~/.gemini/antigravity-cli/settings.json sets "modelProvider": "gemini" so agy.exe uses the key.
        /// </summary>
        public static void ApplyGeminiApiKey(string apiKey, string baseDirectory = null)
        {
            string trimmed = (apiKey ?? string.Empty).Trim();
            bool hasKey = trimmed.Length > 0;

            Environment.SetEnvironmentVariable(GeminiApiKeyEnvVar, hasKey ? trimmed : null);

            if (hasKey && !string.IsNullOrWhiteSpace(baseDirectory))
            {
                EnsureGeminiCliModelProvider(baseDirectory);
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            try
            {
                bool changed = false;
                using (RegistryKey envKey = Registry.CurrentUser.CreateSubKey("Environment"))
                {
                    if (envKey != null)
                    {
                        string existing = envKey.GetValue(GeminiApiKeyEnvVar, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (hasKey)
                        {
                            if (!string.Equals(existing, trimmed, StringComparison.Ordinal))
                            {
                                envKey.SetValue(GeminiApiKeyEnvVar, trimmed, RegistryValueKind.String);
                                changed = true;
                            }
                        }
                        else if (existing != null)
                        {
                            envKey.DeleteValue(GeminiApiKeyEnvVar, throwOnMissingValue: false);
                            changed = true;
                        }

                        if (changed)
                            envKey.Flush();
                    }
                }

                if (changed)
                    NativeMethods.BroadcastEnvironmentChange();

                if (hasKey)
                    Logger.Info("Injected GEMINI_API_KEY into HKCU\\Environment.");
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not update HKCU\\Environment\\{GeminiApiKeyEnvVar}: {ex.Message}");
            }
        }

        /// <summary>
        /// Ensures I:\Apps\GFNUnchained\Gemini\antigravity-cli\settings.json includes "modelProvider": "gemini"
        /// when the user explicitly configures a GEMINI_API_KEY (required by agy CLI for API-key auth).
        /// </summary>
        public static void EnsureGeminiCliModelProvider(string baseDirectory)
        {
            try
            {
                string cliDir = Path.Combine(GetPersistedGeminiDir(baseDirectory), "antigravity-cli");
                Directory.CreateDirectory(cliDir);
                string settingsPath = Path.Combine(cliDir, "settings.json");

                if (!File.Exists(settingsPath))
                {
                    File.WriteAllText(settingsPath, "{\n  \"modelProvider\": \"gemini\"\n}\n", new UTF8Encoding(false));
                    return;
                }

                string existing = File.ReadAllText(settingsPath, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(existing))
                {
                    File.WriteAllText(settingsPath, "{\n  \"modelProvider\": \"gemini\"\n}\n", new UTF8Encoding(false));
                    return;
                }

                if (existing.IndexOf("\"modelProvider\"", StringComparison.OrdinalIgnoreCase) >= 0)
                    return;

                if (existing.StartsWith("{", StringComparison.Ordinal) && existing.EndsWith("}", StringComparison.Ordinal))
                {
                    string inner = existing.Substring(1, existing.Length - 2).Trim();
                    string updated = string.IsNullOrEmpty(inner)
                        ? "{\n  \"modelProvider\": \"gemini\"\n}\n"
                        : "{\n  \"modelProvider\": \"gemini\",\n  " + inner + "\n}\n";
                    File.WriteAllText(settingsPath, updated, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not update antigravity-cli/settings.json: {ex.Message}");
            }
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
