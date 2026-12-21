using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using OpenGFN.AI;

namespace OpenGFN.Core
{
    [DataContract]
    internal sealed class Settings
    {
        public static Settings Current { get; private set; } = new Settings();
        public static string SettingsPath { get; private set; }

        public static List<string> CreateDefaultGoogleDriveExtraFolders() => new List<string>
        {
            @"%USERPROFILE%\Documents",
            @"%USERPROFILE%\Saved Games",
            @"%USERPROFILE%\AppData\LocalLow",
            @"C:\Program Files (x86)\Steam\userdata"
        };

        [DataMember(Name = "settingsSchemaVersion")]
        public int SettingsSchemaVersion { get; set; } = 10;

        [DataMember(Name = "runStartupBatch")]
        public bool RunStartupBatch { get; set; } = false;

        [DataMember(Name = "steam64Enabled")]
        public bool Steam64Enabled { get; set; } = false;

        [DataMember(Name = "steamSilentLaunch")]
        public bool SteamSilentLaunch { get; set; } = false;

        [DataMember(Name = "steamInputEnabled")]
        public bool SteamInputEnabled { get; set; } = false;

        [DataMember(Name = "sessionHotkeysEnabled")]
        public bool SessionHotkeysEnabled { get; set; } = true;

        [DataMember(Name = "installDotNetRuntimes")]
        public bool InstallDotNetRuntimes { get; set; } = true;

        [DataMember(Name = "enableNvapiMaxPerf")]
        public bool EnableNvapiMaxPerf { get; set; } = true;

        [DataMember(Name = "autoHideConsole")]
        public bool AutoHideConsole { get; set; } = true;

        [DataMember(Name = "bingWallpaper")]
        public bool BingWallpaper { get; set; } = false;

        [DataMember(Name = "customWallpaperPath")]
        public string CustomWallpaperPath { get; set; } = string.Empty;

        [DataMember(Name = "jumpIntoActionEnabled")]
        public bool JumpIntoActionEnabled { get; set; } = false;

        [DataMember(Name = "jumpIntoActionTarget")]
        public string JumpIntoActionTarget { get; set; } = string.Empty;

        [DataMember(Name = "appsManifestUrl")]
        public string AppsManifestUrl { get; set; } =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/apps.json";

        [DataMember(Name = "silentAppsManifestUrl")]
        public string SilentAppsManifestUrl { get; set; } =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/silent-apps.json";

        [DataMember(Name = "desktopManifestUrl")]
        public string DesktopManifestUrl { get; set; } =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/desktop.json";

        [DataMember(Name = "gameSavesManifestUrl")]
        public string GameSavesManifestUrl { get; set; } =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/gamesaves.json";

        [DataMember(Name = "registryManifestUrl")]
        public string RegistryManifestUrl { get; set; } =
            "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/registry.json";

        [DataMember(Name = "registryBackupIntervalSeconds")]
        public int RegistryBackupIntervalSeconds { get; set; } = 5;

        [DataMember(Name = "googleDriveAutoBackupEnabled")]
        public bool GoogleDriveAutoBackupEnabled { get; set; } = true;

        [DataMember(Name = "googleDriveRestoreOnBoot")]
        public bool GoogleDriveRestoreOnBoot { get; set; } = false;

        [DataMember(Name = "googleDriveBackupIntervalMinutes")]
        public int GoogleDriveBackupIntervalMinutes { get; set; } = 5;

        [DataMember(Name = "googleDriveSnapshotsToKeep")]
        public int GoogleDriveSnapshotsToKeep { get; set; } = 5;

        [DataMember(Name = "googleDriveExtraFolders")]
        public List<string> GoogleDriveExtraFolders { get; set; } = CreateDefaultGoogleDriveExtraFolders();

        [DataMember(Name = "geminiApiKey")]
        public string GeminiApiKey { get; set; } = string.Empty;

        [DataMember(Name = "localAiAutoStart")]
        public bool LocalAiAutoStart { get; set; } = false;

        [DataMember(Name = "localAiPort")]
        public int LocalAiPort { get; set; } = LocalAiManager.DefaultPort;

        [DataMember(Name = "localAiMcpPort")]
        public int LocalAiMcpPort { get; set; } = LocalAiManager.DefaultMcpPort;

        [DataMember(Name = "localAiContextSize")]
        public int LocalAiContextSize { get; set; } = LocalAiManager.DefaultContextSize;

        [DataMember(Name = "localAiGpuLayers")]
        public int LocalAiGpuLayers { get; set; } = LocalAiManager.DefaultGpuLayers;

        [DataMember(Name = "localAiPcToolsEnabled")]
        public bool LocalAiPcToolsEnabled { get; set; } = true;

        [DataMember(Name = "localAiDesktopControlEnabled")]
        public bool LocalAiDesktopControlEnabled { get; set; } = true;

        [DataMember(Name = "localAiDesktopControlFullAuto")]
        public bool LocalAiDesktopControlFullAuto { get; set; } = false;

        [DataMember(Name = "localAiLlamaCppUrl")]
        public string LocalAiLlamaCppUrl { get; set; } = LocalAiManager.DefaultLlamaCppCudaUrl;

        [DataMember(Name = "localAiCudaRuntimeUrl")]
        public string LocalAiCudaRuntimeUrl { get; set; } = LocalAiManager.DefaultCudaRuntimeUrl;

        [DataMember(Name = "localAiChatAppUrl")]
        public string LocalAiChatAppUrl { get; set; } = CherryStudioConfigurator.DefaultCherryStudioPortableUrl;

        [DataMember(Name = "localAiModelProfile")]
        public string LocalAiModelProfile { get; set; } = LocalAiManager.FastModelProfileId;

        [DataMember(Name = "localAiModelUrl")]
        public string LocalAiModelUrl { get; set; } = LocalAiManager.DefaultModelUrl;

        [DataMember(Name = "localAiMmprojUrl")]
        public string LocalAiMmprojUrl { get; set; } = LocalAiManager.DefaultMmprojUrl;

        [DataMember(Name = "localAiMtpUrl")]
        public string LocalAiMtpUrl { get; set; } = LocalAiManager.DefaultMtpUrl;

        [DataMember(Name = "localAiModelPath")]
        public string LocalAiModelPath { get; set; } = string.Empty;

        [DataMember(Name = "localAiSystemPrompt")]
        public string LocalAiSystemPrompt { get; set; } = LocalAiManager.DefaultSystemPrompt;

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            // DataContractJsonSerializer skips constructors and field initializers.
            // Explicitly seed all non-default values before JSON fields are populated.
            SessionHotkeysEnabled = true;
            InstallDotNetRuntimes = true;
            EnableNvapiMaxPerf = true;
            AutoHideConsole = true;
            RegistryBackupIntervalSeconds = 5;
            GoogleDriveAutoBackupEnabled = true;
            GoogleDriveRestoreOnBoot = false;
            GoogleDriveBackupIntervalMinutes = 5;
            GoogleDriveSnapshotsToKeep = 5;
            GoogleDriveExtraFolders = null;
            AppsManifestUrl = "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/apps.json";
            SilentAppsManifestUrl = "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/silent-apps.json";
            DesktopManifestUrl = "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/desktop.json";
            GameSavesManifestUrl = "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/gamesaves.json";
            RegistryManifestUrl = "https://raw.githubusercontent.com/Hisokaqq/GFN/main/manifests/registry.json";
            CustomWallpaperPath = string.Empty;
            JumpIntoActionTarget = string.Empty;
            GeminiApiKey = string.Empty;
            LocalAiAutoStart = false;
            LocalAiPort = LocalAiManager.DefaultPort;
            LocalAiMcpPort = LocalAiManager.DefaultMcpPort;
            LocalAiContextSize = LocalAiManager.DefaultContextSize;
            LocalAiGpuLayers = LocalAiManager.DefaultGpuLayers;
            LocalAiPcToolsEnabled = true;
            LocalAiDesktopControlEnabled = true;
            LocalAiDesktopControlFullAuto = false;
            LocalAiLlamaCppUrl = LocalAiManager.DefaultLlamaCppCudaUrl;
            LocalAiCudaRuntimeUrl = LocalAiManager.DefaultCudaRuntimeUrl;
            LocalAiChatAppUrl = CherryStudioConfigurator.DefaultCherryStudioPortableUrl;
            LocalAiModelProfile = LocalAiManager.FastModelProfileId;
            LocalAiModelUrl = LocalAiManager.DefaultModelUrl;
            LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;
            LocalAiMtpUrl = LocalAiManager.DefaultMtpUrl;
            LocalAiModelPath = string.Empty;
            LocalAiSystemPrompt = LocalAiManager.DefaultSystemPrompt;
        }

        public static void Load(string baseDirectory)
        {
            Directory.CreateDirectory(baseDirectory);
            SettingsPath = Path.Combine(baseDirectory, "settings.json");

            if (!File.Exists(SettingsPath))
            {
                Current = new Settings();
                Save();
                return;
            }

            try
            {
                string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    var serializer = new DataContractJsonSerializer(typeof(Settings));
                    Current = (Settings)serializer.ReadObject(ms) ?? new Settings();
                    UpgradeSchemaAndPlaceholders(Current);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to parse settings.json ({ex.Message}); using defaults.");
                Current = new Settings();
            }
        }

        private static void UpgradeSchemaAndPlaceholders(Settings loaded)
        {
            var defaults = new Settings();
            bool changed = false;

            if (loaded.SettingsSchemaVersion < 2)
            {
                // Migrate pre-v1.1.5 settings files where DataContractJsonSerializer previously zeroed new bools
                loaded.AutoHideConsole = true;
                loaded.SessionHotkeysEnabled = true;
                loaded.InstallDotNetRuntimes = true;
                loaded.EnableNvapiMaxPerf = true;
                loaded.SettingsSchemaVersion = 2;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 3)
            {
                loaded.GoogleDriveAutoBackupEnabled = true;
                if (loaded.GoogleDriveBackupIntervalMinutes <= 0)
                    loaded.GoogleDriveBackupIntervalMinutes = 5;
                if (loaded.GoogleDriveSnapshotsToKeep < 3 || loaded.GoogleDriveSnapshotsToKeep > 5)
                    loaded.GoogleDriveSnapshotsToKeep = 5;
                loaded.SettingsSchemaVersion = 3;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 4)
            {
                if (loaded.GoogleDriveExtraFolders == null)
                    loaded.GoogleDriveExtraFolders = CreateDefaultGoogleDriveExtraFolders();
                loaded.SettingsSchemaVersion = 4;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 6)
            {
                loaded.LocalAiPcToolsEnabled = true;
                loaded.LocalAiDesktopControlEnabled = true;
                loaded.LocalAiDesktopControlFullAuto = false;
                loaded.LocalAiMcpPort = LocalAiManager.ClampMcpPort(loaded.LocalAiMcpPort, loaded.LocalAiPort);
                loaded.SettingsSchemaVersion = 6;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 8)
            {
                // Migrate legacy Qwen3-Coder and Qwen3.5-35B-A3B MoE defaults to current Fast profile
                if (string.IsNullOrWhiteSpace(loaded.LocalAiModelPath) &&
                    (string.IsNullOrWhiteSpace(loaded.LocalAiModelUrl) || LocalAiManager.IsLegacyDefaultModelUrl(loaded.LocalAiModelUrl)))
                {
                    loaded.LocalAiModelUrl = LocalAiManager.DefaultModelUrl;
                    loaded.LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;
                }
                else if (string.Equals(loaded.LocalAiMmprojUrl?.Trim(), LocalAiManager.LegacyAbliteratedQwen35MoeMmprojUrl, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(loaded.LocalAiModelUrl?.Trim(), LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase))
                {
                    loaded.LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;
                }
                loaded.SettingsSchemaVersion = 8;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 9)
            {
                // Upgrade llama.cpp CUDA engine b13171 -> b13269 (native qwen4exp + PLE/engram + MTP support)
                if (string.IsNullOrWhiteSpace(loaded.LocalAiLlamaCppUrl) ||
                    LocalAiManager.IsLegacyLlamaCppUrl(loaded.LocalAiLlamaCppUrl))
                {
                    loaded.LocalAiLlamaCppUrl = LocalAiManager.DefaultLlamaCppCudaUrl;
                }

                if (loaded.LocalAiCudaRuntimeUrl == null ||
                    LocalAiManager.IsLegacyCudaRuntimeUrl(loaded.LocalAiCudaRuntimeUrl))
                {
                    loaded.LocalAiCudaRuntimeUrl = LocalAiManager.DefaultCudaRuntimeUrl;
                }

                // Upgrade Qwen3.5 presets to Qwen4-35B-A3B
                if (string.IsNullOrWhiteSpace(loaded.LocalAiModelPath) &&
                    (string.IsNullOrWhiteSpace(loaded.LocalAiModelUrl) ||
                     LocalAiManager.IsLegacyDefaultModelUrl(loaded.LocalAiModelUrl) ||
                     LocalAiManager.IsLegacyHeavyModelUrl(loaded.LocalAiModelUrl) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyFastProfileId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyHeavyProfileId, StringComparison.OrdinalIgnoreCase)))
                {
                    loaded.LocalAiModelProfile = LocalAiManager.FastModelProfileId;
                    loaded.LocalAiModelUrl = LocalAiManager.DefaultModelUrl;
                    loaded.LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;
                }

                loaded.SettingsSchemaVersion = 9;
                changed = true;
            }

            if (loaded.SettingsSchemaVersion < 10)
            {
                // Upgrade llama.cpp CUDA engine (b13171 / b13269 -> b13584)
                if (string.IsNullOrWhiteSpace(loaded.LocalAiLlamaCppUrl) ||
                    LocalAiManager.IsLegacyLlamaCppUrl(loaded.LocalAiLlamaCppUrl))
                {
                    loaded.LocalAiLlamaCppUrl = LocalAiManager.DefaultLlamaCppCudaUrl;
                }

                if (loaded.LocalAiCudaRuntimeUrl == null ||
                    LocalAiManager.IsLegacyCudaRuntimeUrl(loaded.LocalAiCudaRuntimeUrl))
                {
                    loaded.LocalAiCudaRuntimeUrl = LocalAiManager.DefaultCudaRuntimeUrl;
                }

                // Replace previous dual models (Huihui Qwen4 Q8_0 + Heavy Qwen3.8-Flash-Next 125B) with single unrestricted DealignAI Qwen4-35B-A3B Q6_K + MTP + Vision
                if (string.IsNullOrWhiteSpace(loaded.LocalAiModelPath) &&
                    (string.IsNullOrWhiteSpace(loaded.LocalAiModelUrl) ||
                     LocalAiManager.IsLegacyDefaultModelUrl(loaded.LocalAiModelUrl) ||
                     LocalAiManager.IsLegacyHeavyModelUrl(loaded.LocalAiModelUrl) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyFastQwen4ProfileId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyHeavyQwen38ProfileId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyHeavyProfileId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(loaded.LocalAiModelProfile?.Trim(), LocalAiManager.LegacyFastProfileId, StringComparison.OrdinalIgnoreCase)))
                {
                    loaded.LocalAiModelProfile = LocalAiManager.FastModelProfileId;
                    loaded.LocalAiModelUrl = LocalAiManager.DefaultModelUrl;
                    loaded.LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;
                    loaded.LocalAiMtpUrl = LocalAiManager.DefaultMtpUrl;
                }

                // Upgrade default 64K context window to 128K (131072) for DealignAI Qwen4 Q6_K (20 KiB/tok KV)
                if (loaded.LocalAiContextSize == 65536)
                {
                    loaded.LocalAiContextSize = LocalAiManager.DefaultContextSize;
                }

                loaded.SettingsSchemaVersion = 10;
                changed = true;
            }

            if (loaded.GoogleDriveExtraFolders == null)
            {
                loaded.GoogleDriveExtraFolders = new List<string>();
                changed = true;
            }
            else
            {
                var cleaned = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string raw in loaded.GoogleDriveExtraFolders)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        changed = true;
                        continue;
                    }
                    string trimmed = raw.Trim();
                    if (seen.Add(trimmed))
                        cleaned.Add(trimmed);
                    else
                        changed = true;
                }
                loaded.GoogleDriveExtraFolders = cleaned;
            }

            if (IsPlaceholder(loaded.AppsManifestUrl) && !IsPlaceholder(defaults.AppsManifestUrl))
            { loaded.AppsManifestUrl = defaults.AppsManifestUrl; changed = true; }
            if (IsPlaceholder(loaded.SilentAppsManifestUrl) && !IsPlaceholder(defaults.SilentAppsManifestUrl))
            { loaded.SilentAppsManifestUrl = defaults.SilentAppsManifestUrl; changed = true; }
            if (IsPlaceholder(loaded.DesktopManifestUrl) && !IsPlaceholder(defaults.DesktopManifestUrl))
            { loaded.DesktopManifestUrl = defaults.DesktopManifestUrl; changed = true; }
            if (IsPlaceholder(loaded.GameSavesManifestUrl) && !IsPlaceholder(defaults.GameSavesManifestUrl))
            { loaded.GameSavesManifestUrl = defaults.GameSavesManifestUrl; changed = true; }
            if (IsPlaceholder(loaded.RegistryManifestUrl) && !IsPlaceholder(defaults.RegistryManifestUrl))
            { loaded.RegistryManifestUrl = defaults.RegistryManifestUrl; changed = true; }

            int clampedPort = LocalAiManager.ClampPort(loaded.LocalAiPort);
            if (loaded.LocalAiPort != clampedPort)
            { loaded.LocalAiPort = clampedPort; changed = true; }

            int clampedMcpPort = LocalAiManager.ClampMcpPort(loaded.LocalAiMcpPort, loaded.LocalAiPort);
            if (loaded.LocalAiMcpPort != clampedMcpPort)
            { loaded.LocalAiMcpPort = clampedMcpPort; changed = true; }

            int clampedCtx = LocalAiManager.ClampContextSize(loaded.LocalAiContextSize);
            if (loaded.LocalAiContextSize != clampedCtx)
            { loaded.LocalAiContextSize = clampedCtx; changed = true; }

            int clampedNgl = LocalAiManager.ClampGpuLayers(loaded.LocalAiGpuLayers);
            if (loaded.LocalAiGpuLayers != clampedNgl)
            { loaded.LocalAiGpuLayers = clampedNgl; changed = true; }

            if (string.IsNullOrWhiteSpace(loaded.LocalAiLlamaCppUrl))
            { loaded.LocalAiLlamaCppUrl = LocalAiManager.DefaultLlamaCppCudaUrl; changed = true; }

            if (loaded.LocalAiCudaRuntimeUrl == null)
            { loaded.LocalAiCudaRuntimeUrl = LocalAiManager.DefaultCudaRuntimeUrl; changed = true; }

            if (string.IsNullOrWhiteSpace(loaded.LocalAiChatAppUrl))
            { loaded.LocalAiChatAppUrl = CherryStudioConfigurator.DefaultCherryStudioPortableUrl; changed = true; }

            string normalizedProfile = LocalAiManager.InferModelProfile(loaded.LocalAiModelProfile, loaded.LocalAiModelUrl);
            if (!string.Equals(loaded.LocalAiModelProfile, normalizedProfile, StringComparison.Ordinal))
            { loaded.LocalAiModelProfile = normalizedProfile; changed = true; }

            if (string.IsNullOrWhiteSpace(loaded.LocalAiModelUrl))
            { loaded.LocalAiModelUrl = LocalAiManager.GetDefaultModelUrlForProfile(normalizedProfile); changed = true; }

            if (loaded.LocalAiMmprojUrl == null)
            { loaded.LocalAiMmprojUrl = LocalAiManager.GetDefaultMmprojUrlForProfile(normalizedProfile); changed = true; }

            if (loaded.LocalAiMtpUrl == null)
            { loaded.LocalAiMtpUrl = LocalAiManager.GetDefaultMtpUrlForProfile(normalizedProfile); changed = true; }

            if (loaded.LocalAiModelPath == null)
            { loaded.LocalAiModelPath = string.Empty; changed = true; }

            if (loaded.LocalAiSystemPrompt == null ||
                string.Equals(loaded.LocalAiSystemPrompt.Trim(), LocalAiManager.PreviousDefaultSystemPrompt, StringComparison.Ordinal) ||
                string.Equals(loaded.LocalAiSystemPrompt.Trim(), LocalAiManager.PreviousV1BSystemPrompt, StringComparison.Ordinal) ||
                string.Equals(loaded.LocalAiSystemPrompt.Trim(), LocalAiManager.PreviousV2SystemPrompt, StringComparison.Ordinal) ||
                string.Equals(loaded.LocalAiSystemPrompt.Trim(), LocalAiManager.PreviousV3SystemPrompt, StringComparison.Ordinal))
            { loaded.LocalAiSystemPrompt = LocalAiManager.DefaultSystemPrompt; changed = true; }

            if (changed)
                Save();
        }

        private static bool IsPlaceholder(string url) =>
            string.IsNullOrWhiteSpace(url) || url.IndexOf("your-org/OpenGFN", StringComparison.OrdinalIgnoreCase) >= 0;

        public static void Save()
        {
            if (string.IsNullOrEmpty(SettingsPath))
                return;

            try
            {
                using (var ms = new MemoryStream())
                {
                    var serializer = new DataContractJsonSerializer(typeof(Settings));
                    serializer.WriteObject(ms, Current);
                    File.WriteAllBytes(SettingsPath, ms.ToArray());
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to save settings.json: {ex.Message}");
            }
        }
    }
}
