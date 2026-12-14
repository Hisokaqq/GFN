using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.AI
{
    /// <summary>
    /// Installs, persists, pre-configures, and launches portable Cherry Studio under
    /// I:\Apps\GFNUnchained\LocalAI\ChatApp\ with all app data and chat history persisted
    /// under I:\Apps\GFNUnchained\LocalAI\chat-data\.
    /// </summary>
    internal static class CherryStudioConfigurator
    {
        // Verified HTTP 200 Windows x64 portable release (349,918,424 bytes, no .msi or admin installer)
        public const string DefaultCherryStudioPortableUrl =
            "https://github.com/CherryHQ/cherry-studio/releases/download/v2.2.8/Cherry-Studio-2.2.8-win-x64-portable.exe";

        public const string PortableExeFileName = "Cherry-Studio-portable.exe";
        public const string ProviderId = "gfn-local-ai";
        public const string ProviderName = "GFN Local AI (llama.cpp)";
        public const string McpServerId = "gfn-unchained-desktop-mcp";
        public const string McpServerName = "GFN Unchained PC & Desktop Control";
        public const string WebSearchProviderId = "duckduckgo";

        // Node.js/Electron JSON.parse rejects UTF-8 BOM (0xEF 0xBB 0xBF), which Encoding.UTF8 emits on .NET Framework 4.8.
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public static string GetChatAppDir(string baseDirectory) =>
            Path.Combine(LocalAiManager.GetRootDir(baseDirectory), "ChatApp");

        public static string GetChatAppExePath(string baseDirectory) =>
            Path.Combine(GetChatAppDir(baseDirectory), PortableExeFileName);

        public static string GetChatDataDir(string baseDirectory) =>
            Path.Combine(LocalAiManager.GetRootDir(baseDirectory), "chat-data");

        public static string GetDatabasePath(string baseDirectory) =>
            Path.Combine(GetChatDataDir(baseDirectory), "Data", "cherrystudio.sqlite");

        public static string GetPresetJsonPath(string baseDirectory) =>
            Path.Combine(GetChatDataDir(baseDirectory), "gfn-cherry-preset.json");

        public static string GetMcpImportJsonPath(string baseDirectory) =>
            Path.Combine(GetChatDataDir(baseDirectory), "mcp-import.json");

        public static string GetBootConfigPath(string userHomeOverride = null)
        {
            string home = !string.IsNullOrWhiteSpace(userHomeOverride)
                ? userHomeOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".cherrystudio", "boot-config.json");
        }

        public static bool IsChatAppInstalled(string baseDirectory)
        {
            try
            {
                string exe = GetChatAppExePath(baseDirectory);
                return File.Exists(exe) && new FileInfo(exe).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public static string BuildUniqueModelId(string modelAlias)
        {
            string alias = string.IsNullOrWhiteSpace(modelAlias) ? LocalAiManager.DefaultModelAlias : modelAlias.Trim();
            return $"{ProviderId}::{alias}";
        }

        /// <summary>
        /// Guarantees Cherry Studio stores all SQLite databases, chats, and Chromium state under
        /// I:\Apps\GFNUnchained\LocalAI\chat-data\ by:
        /// 1. Linking ChatApp\data -> chat-data via directory junction (mklink /J on Windows).
        /// 2. Writing %USERPROFILE%\.cherrystudio\boot-config.json with app.user_data_path pointing to chat-data.
        /// </summary>
        public static void EnsurePersistentDataLayout(string baseDirectory, string userHomeOverride = null)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return;

            string chatAppDir = GetChatAppDir(baseDirectory);
            string chatDataDir = GetChatDataDir(baseDirectory);
            Directory.CreateDirectory(chatAppDir);
            Directory.CreateDirectory(chatDataDir);

            // 1. Junction ChatApp\data -> LocalAI\chat-data (matches Cherry Studio's portable fallback path)
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                EnsureDataJunctionWindows(Path.Combine(chatAppDir, "data"), chatDataDir);
            }

            // 2. Write %USERPROFILE%\.cherrystudio\boot-config.json (matches Cherry Studio's BootConfigService)
            try
            {
                string bootConfigPath = GetBootConfigPath(userHomeOverride);
                string bootConfigDir = Path.GetDirectoryName(bootConfigPath);
                if (!string.IsNullOrEmpty(bootConfigDir))
                    Directory.CreateDirectory(bootConfigDir);

                Dictionary<string, object> root = null;
                if (File.Exists(bootConfigPath))
                {
                    try
                    {
                        root = MiniJson.ParseObject(File.ReadAllText(bootConfigPath, Encoding.UTF8));
                    }
                    catch
                    {
                        root = null;
                    }
                }
                if (root == null)
                    root = new Dictionary<string, object>(StringComparer.Ordinal);

                var userDataMap = root.TryGetValue("app.user_data_path", out object existingMap) &&
                                  existingMap is Dictionary<string, object> existingDict
                    ? existingDict
                    : new Dictionary<string, object>(StringComparer.Ordinal);

                string fullChatData = Path.GetFullPath(chatDataDir);
                // Cherry Studio normalizes Windows portable exe path as path.join(PORTABLE_EXECUTABLE_DIR, 'cherry-studio-portable.exe')
                string normalizedPortableKey = Path.Combine(Path.GetFullPath(chatAppDir), "cherry-studio-portable.exe");
                string exactExeKey = Path.GetFullPath(GetChatAppExePath(baseDirectory));

                userDataMap[normalizedPortableKey] = fullChatData;
                if (!string.Equals(exactExeKey, normalizedPortableKey, StringComparison.Ordinal))
                    userDataMap[exactExeKey] = fullChatData;

                root["app.user_data_path"] = userDataMap;

                string tmp = bootConfigPath + ".tmp";
                File.WriteAllText(tmp, MiniJson.Serialize(root), Utf8NoBom);
                if (File.Exists(bootConfigPath))
                    File.Delete(bootConfigPath);
                File.Move(tmp, bootConfigPath);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not update Cherry Studio boot-config.json: {ex.Message}");
            }
        }

        private static void EnsureDataJunctionWindows(string linkPath, string targetDir)
        {
            try
            {
                if (Directory.Exists(linkPath))
                {
                    FileAttributes attrs = File.GetAttributes(linkPath);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return;

                    // Migrate any pre-existing files from ChatApp\data into LocalAI\chat-data before creating junction.
                    CopyDirectoryContents(linkPath, targetDir);
                    Directory.Delete(linkPath, recursive: true);
                }
                else if (File.Exists(linkPath))
                {
                    File.Delete(linkPath);
                }

                using (Process proc = SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    proc?.WaitForExit(5000);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not link Cherry Studio data directory ({linkPath} -> {targetDir}): {ex.Message}");
            }
        }

        private static void CopyDirectoryContents(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(file));
                if (!File.Exists(dest))
                    File.Copy(file, dest, overwrite: false);
            }
            foreach (string sub in Directory.GetDirectories(sourceDir))
            {
                CopyDirectoryContents(sub, Path.Combine(targetDir, Path.GetFileName(sub)));
            }
        }

        /// <summary>
        /// Writes persistent JSON preset & MCP import files under LocalAI\chat-data\ for transparency,
        /// diagnostics, and optional manual import in Cherry Studio.
        /// </summary>
        public static void WritePresetFiles(string baseDirectory, Settings settings)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return;

            Settings s = settings ?? Settings.Current ?? new Settings();
            string chatDataDir = GetChatDataDir(baseDirectory);
            Directory.CreateDirectory(chatDataDir);

            int llamaPort = LocalAiManager.ClampPort(s.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(s.LocalAiMcpPort, llamaPort);
            string apiUrl = LocalAiManager.BuildApiBaseUrl(llamaPort);
            string mcpUrl = LocalAiManager.BuildMcpEndpointUrl(mcpPort, llamaPort);
            string modelPath = LocalAiManager.ResolveModelPath(baseDirectory, s.LocalAiModelPath, s.LocalAiModelUrl);
            string modelAlias = LocalAiManager.DeriveModelAlias(modelPath);

            var preset = new Dictionary<string, object>
            {
                ["provider"] = new Dictionary<string, object>
                {
                    ["id"] = ProviderId,
                    ["name"] = ProviderName,
                    ["type"] = "openai-compatible",
                    ["apiBaseUrl"] = apiUrl,
                    ["apiKey"] = "local-no-key",
                    ["modelId"] = modelAlias,
                    ["uniqueModelId"] = BuildUniqueModelId(modelAlias),
                    ["contextWindow"] = LocalAiManager.ClampContextSize(s.LocalAiContextSize),
                    ["capabilities"] = new List<object> { "function-call", "reasoning", "image-recognition" },
                    ["thinkingModes"] = new List<object> { "none", "low", "medium", "high" }
                },
                ["systemPrompt"] = s.LocalAiSystemPrompt ?? LocalAiManager.DefaultSystemPrompt,
                ["webSearch"] = new Dictionary<string, object>
                {
                    ["enabled"] = true,
                    ["autoSearchWhenNeeded"] = true,
                    ["manualTogglePinned"] = true,
                    ["provider"] = WebSearchProviderId,
                    ["fetchProvider"] = "fetch"
                },
                ["mcpServer"] = new Dictionary<string, object>
                {
                    ["id"] = McpServerId,
                    ["name"] = McpServerName,
                    ["type"] = "streamableHttp",
                    ["url"] = mcpUrl,
                    ["longRunning"] = true,
                    ["timeout"] = 120
                }
            };

            WriteTextAtomic(GetPresetJsonPath(baseDirectory), MiniJson.Serialize(preset));

            var mcpImport = new Dictionary<string, object>
            {
                ["mcpServers"] = new Dictionary<string, object>
                {
                    [McpServerId] = new Dictionary<string, object>
                    {
                        ["name"] = McpServerName,
                        ["type"] = "streamableHttp",
                        ["url"] = mcpUrl,
                        ["longRunning"] = true,
                        ["timeout"] = 120
                    }
                }
            };

            WriteTextAtomic(GetMcpImportJsonPath(baseDirectory), MiniJson.Serialize(mcpImport));
        }

        /// <summary>
        /// Pre-configures Cherry Studio's SQLite database (Data\cherrystudio.sqlite) directly via
        /// zero-NuGet native SQLite P/Invoke (winsqlite3.dll on Windows, libsqlite3 on macOS/Linux):
        /// - Provider pointing to http://127.0.0.1:8080/v1 with Qwen3-Coder-30B-A3B
        /// - Unrestricted system prompt on the active/default assistant
        /// - Web Search pre-configured with no-API-key DuckDuckGo (both auto search & manual toggle pinned)
        /// - Local MCP server (streamableHttp http://127.0.0.1:8095/mcp) registered and linked to assistants
        /// </summary>
        public static bool ApplyDatabaseConfiguration(
            string baseDirectory,
            Settings settings = null,
            string databasePathOverride = null)
        {
            string dbPath = !string.IsNullOrWhiteSpace(databasePathOverride)
                ? databasePathOverride
                : GetDatabasePath(baseDirectory);

            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return false;

            Settings s = settings ?? Settings.Current ?? new Settings();
            int llamaPort = LocalAiManager.ClampPort(s.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(s.LocalAiMcpPort, llamaPort);
            int ctxSize = LocalAiManager.ClampContextSize(s.LocalAiContextSize);
            string apiUrl = LocalAiManager.BuildApiBaseUrl(llamaPort);
            string mcpUrl = LocalAiManager.BuildMcpEndpointUrl(mcpPort, llamaPort);
            string modelPath = LocalAiManager.ResolveModelPath(baseDirectory, s.LocalAiModelPath, s.LocalAiModelUrl);
            string modelAlias = LocalAiManager.DeriveModelAlias(modelPath);
            string uniqueModelId = BuildUniqueModelId(modelAlias);
            string basePrompt = s.LocalAiSystemPrompt ?? LocalAiManager.DefaultSystemPrompt;
            string systemPrompt = basePrompt.IndexOf(VmContextManager.LocalAiContextHeader, StringComparison.OrdinalIgnoreCase) >= 0
                ? basePrompt
                : (string.IsNullOrWhiteSpace(basePrompt)
                    ? VmContextManager.BuildLocalAiContextBlock(baseDirectory, s)
                    : basePrompt.TrimEnd() + "\n\n" + VmContextManager.BuildLocalAiContextBlock(baseDirectory, s));
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            string endpointConfigsJson = MiniJson.Serialize(new Dictionary<string, object>
            {
                ["openai-chat-completions"] = new Dictionary<string, object>
                {
                    ["adapterFamily"] = "openai-compatible",
                    ["baseUrl"] = apiUrl,
                    ["reasoningFormat"] = new Dictionary<string, object>
                    {
                        ["type"] = "openai-chat"
                    }
                }
            });

            string reasoningConfigJson = MiniJson.Serialize(new Dictionary<string, object>
            {
                ["controls"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["kind"] = "effort",
                        ["values"] = new List<object> { "none", "low", "medium", "high" }
                    },
                    new Dictionary<string, object>
                    {
                        ["kind"] = "budget",
                        ["min"] = 0,
                        ["max"] = 81920
                    }
                },
                ["supportedEfforts"] = new List<object> { "none", "low", "medium", "high" },
                ["selectableEfforts"] = new List<object> { "none", "low", "medium", "high" },
                ["thinkingTokenLimits"] = new Dictionary<string, object>
                {
                    ["min"] = 0,
                    ["max"] = 81920
                },
                ["defaultEffort"] = "medium"
            });

            string apiKeysJson = MiniJson.Serialize(new List<object>
            {
                new Dictionary<string, object>
                {
                    ["id"] = "gfn-local-key",
                    ["key"] = "local-no-key",
                    ["label"] = "Local CUDA",
                    ["isEnabled"] = true
                }
            });

            string authConfigJson = MiniJson.Serialize(new Dictionary<string, object>
            {
                ["type"] = "api-key",
                ["required"] = false
            });

            string assistantSettingsJson = MiniJson.Serialize(new Dictionary<string, object>
            {
                ["temperature"] = 0.2,
                ["enableTemperature"] = true,
                ["topP"] = 1,
                ["enableTopP"] = false,
                ["maxTokens"] = 8192,
                ["enableMaxTokens"] = false,
                ["streamOutput"] = true,
                ["reasoning_effort"] = "medium",
                ["mcpMode"] = "auto",
                ["maxToolCalls"] = 100,
                ["enableMaxToolCalls"] = true,
                ["enableWebSearch"] = true,
                ["enableGenerateImage"] = false
            });

            IntPtr db = IntPtr.Zero;
            try
            {
                int rc = NativeSqlite.OpenReadWrite(dbPath, out db);
                if (rc != 0 || db == IntPtr.Zero)
                {
                    Logger.Warn($"Cherry Studio DB open returned code {rc} for {dbPath}.");
                    return false;
                }

                NativeSqlite.Execute(db, "PRAGMA busy_timeout = 5000;");
                NativeSqlite.Execute(db, "PRAGMA foreign_keys = ON;");

                if (!NativeSqlite.TableExists(db, "user_provider") ||
                    !NativeSqlite.TableExists(db, "user_model") ||
                    !NativeSqlite.TableExists(db, "preference"))
                {
                    return false;
                }

                NativeSqlite.Execute(db, "BEGIN IMMEDIATE;");
                try
                {
                    // 1. Upsert local OpenAI-compatible provider pointing to http://127.0.0.1:8080/v1
                    string upsertProviderSql = $@"
INSERT INTO user_provider (
    provider_id, preset_provider_id, name, endpoint_configs, default_chat_endpoint,
    api_keys, auth_config, is_enabled, order_key, created_at, updated_at
) VALUES (
    {SqlStr(ProviderId)}, NULL, {SqlStr(ProviderName)}, {SqlStr(endpointConfigsJson)}, 'openai-chat-completions',
    {SqlStr(apiKeysJson)}, {SqlStr(authConfigJson)}, 1, 'a0', {nowMs}, {nowMs}
)
ON CONFLICT(provider_id) DO UPDATE SET
    name = excluded.name,
    endpoint_configs = excluded.endpoint_configs,
    default_chat_endpoint = excluded.default_chat_endpoint,
    api_keys = excluded.api_keys,
    auth_config = excluded.auth_config,
    is_enabled = 1,
    updated_at = excluded.updated_at;";
                    NativeSqlite.ExecuteOrThrow(db, upsertProviderSql);

                    // 2. Upsert active unrestricted model (Thinking Off/Low/Medium/High + Vision + Function Calling)
                    //    and remove inactive local model entries so Cherry Studio always defaults to the active profile.
                    string profileTag = string.Equals(modelAlias, LocalAiManager.HeavyModelAlias, StringComparison.OrdinalIgnoreCase)
                        ? "Heavy • Unrestricted • Thinking + Vision"
                        : string.Equals(modelAlias, LocalAiManager.DefaultModelAlias, StringComparison.OrdinalIgnoreCase)
                            ? "Fast • Unrestricted • Thinking + Vision"
                            : "Unrestricted • Thinking + Vision";

                    string upsertModelSql = $@"
INSERT INTO user_model (
    id, provider_id, model_id, preset_model_id, name, ""group"",
    capabilities, input_modalities, input_modalities_explicit, output_modalities,
    endpoint_types, context_window, supports_streaming, reasoning,
    is_enabled, is_hidden, is_deprecated, order_key, created_at, updated_at
) VALUES (
    {SqlStr(uniqueModelId)}, {SqlStr(ProviderId)}, {SqlStr(modelAlias)}, NULL,
    {SqlStr(modelAlias + " (" + profileTag + ")")}, 'Local CUDA',
    '[""function-call"",""reasoning"",""image-recognition""]', '[""text"",""image""]', 1, '[""text""]',
    '[""openai-chat-completions""]', {ctxSize}, 1, {SqlStr(reasoningConfigJson)},
    1, 0, 0, 'a0', {nowMs}, {nowMs}
)
ON CONFLICT(id) DO UPDATE SET
    preset_model_id = NULL,
    name = excluded.name,
    capabilities = excluded.capabilities,
    input_modalities = excluded.input_modalities,
    input_modalities_explicit = 1,
    output_modalities = excluded.output_modalities,
    endpoint_types = excluded.endpoint_types,
    context_window = excluded.context_window,
    supports_streaming = 1,
    reasoning = excluded.reasoning,
    is_enabled = 1,
    is_hidden = 0,
    is_deprecated = 0,
    updated_at = excluded.updated_at;";
                    NativeSqlite.ExecuteOrThrow(db, upsertModelSql);

                    NativeSqlite.Execute(
                        db,
                        $"DELETE FROM user_model WHERE provider_id = {SqlStr(ProviderId)} AND id != {SqlStr(uniqueModelId)};");

                    // 3. Configure preferences: default model, skip cloud onboarding, DuckDuckGo auto + manual Web Search
                    UpsertPreference(db, "chat.default_model_id", MiniJson.Serialize(uniqueModelId), nowMs);
                    UpsertPreference(db, "app.onboarding.provider_setup.status", "\"completed\"", nowMs);
                    UpsertPreference(db, "chat.web_search.default_search_keywords_provider", MiniJson.Serialize(WebSearchProviderId), nowMs);
                    UpsertPreference(db, "chat.web_search.default_fetch_urls_provider", "\"fetch\"", nowMs);
                    UpsertPreference(db, "chat.web_search.model_tools_preferred", "true", nowMs);
                    UpsertPreference(db, "chat.input.toolbar.pinned_tools", "[\"composer:new-conversation\",\"web-search\"]", nowMs);

                    // 4. Register GFN Unchained local MCP server (streamableHttp -> http://127.0.0.1:8095/mcp)
                    if (NativeSqlite.TableExists(db, "mcp_server"))
                    {
                        string mcpDescription = "Local PC tools (files, portable pwsh.exe), Web Search/Fetch, and Windows Desktop GUI Control with OCR + Vision fallback.";
                        string upsertMcpSql = $@"
INSERT INTO mcp_server (
    id, name, type, description, base_url, long_running, timeout,
    sort_order, is_active, install_source, is_trusted, trusted_at, installed_at, created_at, updated_at
) VALUES (
    {SqlStr(McpServerId)}, {SqlStr(McpServerName)}, 'streamableHttp', {SqlStr(mcpDescription)},
    {SqlStr(mcpUrl)}, 1, 120,
    0, 1, 'manual', 1, {nowMs}, {nowMs}, {nowMs}, {nowMs}
)
ON CONFLICT(id) DO UPDATE SET
    name = excluded.name,
    type = 'streamableHttp',
    description = excluded.description,
    base_url = excluded.base_url,
    long_running = 1,
    timeout = 120,
    is_active = 1,
    is_trusted = 1,
    updated_at = excluded.updated_at;";
                        NativeSqlite.ExecuteOrThrow(db, upsertMcpSql);
                    }

                    // 5. Update default/local assistant(s) with unrestricted prompt, local model, Web Search + MCP auto mode
                    if (NativeSqlite.TableExists(db, "assistant"))
                    {
                        string updateAssistantSql = $@"
UPDATE assistant
SET prompt = {SqlStr(systemPrompt)},
    model_id = {SqlStr(uniqueModelId)},
    settings = {SqlStr(assistantSettingsJson)},
    updated_at = {nowMs}
WHERE deleted_at IS NULL
  AND (model_id IS NULL OR model_id LIKE 'cherryai::%' OR model_id LIKE '{ProviderId}::%' OR name IN ('Cherie', 'Cherry 助手', 'GFN Local AI'));";
                        NativeSqlite.ExecuteOrThrow(db, updateAssistantSql);
                    }

                    // 6. Link active assistants to GFN Unchained MCP server
                    if (NativeSqlite.TableExists(db, "assistant_mcp_server") &&
                        NativeSqlite.TableExists(db, "assistant") &&
                        NativeSqlite.TableExists(db, "mcp_server"))
                    {
                        string linkSql = $@"
INSERT OR IGNORE INTO assistant_mcp_server (assistant_id, mcp_server_id, created_at, updated_at)
SELECT id, {SqlStr(McpServerId)}, {nowMs}, {nowMs}
FROM assistant
WHERE deleted_at IS NULL;";
                        NativeSqlite.ExecuteOrThrow(db, linkSql);
                    }

                    NativeSqlite.ExecuteOrThrow(db, "COMMIT;");
                    Logger.Success($"Pre-configured Cherry Studio DB: provider={apiUrl}, model={modelAlias}, webSearch={WebSearchProviderId}, mcp={mcpUrl}.");
                    return true;
                }
                catch
                {
                    try { NativeSqlite.Execute(db, "ROLLBACK;"); } catch { }
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not pre-configure Cherry Studio SQLite DB ({dbPath}): {ex.Message}");
                return false;
            }
            finally
            {
                if (db != IntPtr.Zero)
                    NativeSqlite.Close(db);
            }
        }

        private static void UpsertPreference(IntPtr db, string key, string jsonValue, long nowMs)
        {
            string sql = $@"
INSERT INTO preference (scope, ""key"", value, created_at, updated_at)
VALUES ('default', {SqlStr(key)}, {SqlStr(jsonValue)}, {nowMs}, {nowMs})
ON CONFLICT(scope, ""key"") DO UPDATE SET
    value = excluded.value,
    updated_at = excluded.updated_at;";
            NativeSqlite.ExecuteOrThrow(db, sql);
        }

        private static string SqlStr(string value) =>
            "'" + (value ?? string.Empty).Replace("'", "''") + "'";

        public static ProcessStartInfo BuildLaunchStartInfo(string baseDirectory)
        {
            string exePath = GetChatAppExePath(baseDirectory);
            string chatAppDir = GetChatAppDir(baseDirectory);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = chatAppDir
            };
            psi.EnvironmentVariables["PORTABLE_EXECUTABLE_DIR"] = chatAppDir;
            psi.EnvironmentVariables["PORTABLE_EXECUTABLE_FILE"] = exePath;
            return psi;
        }

        public static bool IsChatAppRunning()
        {
            try
            {
                foreach (string name in new[] { "Cherry Studio", "Cherry-Studio-portable", "cherrystudio" })
                {
                    Process[] procs = Process.GetProcessesByName(name);
                    try
                    {
                        foreach (Process p in procs)
                        {
                            try
                            {
                                if (!p.HasExited)
                                    return true;
                            }
                            catch { }
                        }
                    }
                    finally
                    {
                        foreach (Process p in procs)
                            try { p.Dispose(); } catch { }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Ensures persistent chat-data storage, applies Cherry Studio pre-configuration,
        /// and launches portable Cherry Studio via SteamDetach.StartClean.
        /// </summary>
        public static void LaunchChatApp(string baseDirectory, Settings settings = null)
        {
            Settings s = settings ?? Settings.Current ?? new Settings();
            string exePath = GetChatAppExePath(baseDirectory);
            if (!File.Exists(exePath))
                throw new FileNotFoundException($"Portable Cherry Studio is not installed yet at '{exePath}'. Click Install first.");

            EnsurePersistentDataLayout(baseDirectory);
            WritePresetFiles(baseDirectory, s);

            if (IsChatAppRunning() && TryFocusCherryStudioWindow())
            {
                Logger.Info("Brought running Cherry Studio window to foreground.");
                return;
            }

            bool dbConfigured = ApplyDatabaseConfiguration(baseDirectory, s);

            Process proc = SteamDetach.StartClean(BuildLaunchStartInfo(baseDirectory));
            if (proc == null)
                throw new InvalidOperationException("Failed to launch portable Cherry Studio.");

            Logger.Success($"Launched portable Cherry Studio (PID {proc.Id}) with persistent data: {GetChatDataDir(baseDirectory)}");
            proc.Dispose();

            // On first-ever run before cherrystudio.sqlite exists, watch for DB creation and apply config automatically.
            if (!dbConfigured)
            {
                StartFirstRunDbSyncWatcher(baseDirectory, s);
            }
        }

        private static void StartFirstRunDbSyncWatcher(string baseDirectory, Settings settings)
        {
            Task.Run(async () =>
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(40);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1200).ConfigureAwait(false);
                    try
                    {
                        if (ApplyDatabaseConfiguration(baseDirectory, settings))
                            return;
                    }
                    catch
                    {
                    }
                }
            });
        }

        private static bool TryFocusCherryStudioWindow()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;

            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((hwnd, lParam) =>
            {
                if (!NativeMethods.IsWindowVisible(hwnd))
                    return true;

                var sb = new StringBuilder(256);
                NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
                string title = sb.ToString();
                if (title.IndexOf("Cherry Studio", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found == IntPtr.Zero)
                return false;

            if (NativeMethods.IsIconic(found))
                NativeMethods.ShowWindow(found, NativeMethods.SW_RESTORE);
            NativeMethods.SetForegroundWindow(found);
            return true;
        }

        private static void WriteTextAtomic(string targetPath, string text)
        {
            string tempPath = targetPath + ".tmp";
            File.WriteAllText(tempPath, text ?? string.Empty, Utf8NoBom);
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            File.Move(tempPath, targetPath);
        }

        /// <summary>
        /// Zero-NuGet P/Invoke wrapper over Windows inbox winsqlite3.dll (and libsqlite3 on macOS/Linux for tests).
        /// Uses explicit null-terminated UTF-8 byte arrays for net48 + net11.0 compatibility.
        /// </summary>
        internal static class NativeSqlite
        {
            private const int SQLITE_OPEN_READWRITE = 0x00000002;
            private const int SQLITE_OPEN_CREATE = 0x00000004;

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinOpenV2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinClose(IntPtr db);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinExec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errMsg);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
            private static extern void WinFree(IntPtr ptr);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinPrepareV2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinStep(IntPtr stmt);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr WinColumnText(IntPtr stmt, int col);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
            private static extern int WinFinalize(IntPtr stmt);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixOpenV2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixClose(IntPtr db);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixExec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errMsg);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
            private static extern void UnixFree(IntPtr ptr);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixPrepareV2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixStep(IntPtr stmt);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr UnixColumnText(IntPtr stmt, int col);

            [DllImport("libsqlite3", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
            private static extern int UnixFinalize(IntPtr stmt);

            private static bool IsWin => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

            private static byte[] ToUtf8Z(string value)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
                byte[] z = new byte[utf8.Length + 1];
                Buffer.BlockCopy(utf8, 0, z, 0, utf8.Length);
                return z;
            }

            public static int OpenReadWrite(string path, out IntPtr db)
            {
                byte[] p = ToUtf8Z(path);
                return IsWin
                    ? WinOpenV2(p, out db, SQLITE_OPEN_READWRITE, IntPtr.Zero)
                    : UnixOpenV2(p, out db, SQLITE_OPEN_READWRITE, IntPtr.Zero);
            }

            public static int OpenOrCreate(string path, out IntPtr db)
            {
                byte[] p = ToUtf8Z(path);
                int flags = SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE;
                return IsWin
                    ? WinOpenV2(p, out db, flags, IntPtr.Zero)
                    : UnixOpenV2(p, out db, flags, IntPtr.Zero);
            }

            public static void Close(IntPtr db)
            {
                if (db == IntPtr.Zero) return;
                if (IsWin) WinClose(db);
                else UnixClose(db);
            }

            public static int Execute(IntPtr db, string sql)
            {
                byte[] bytes = ToUtf8Z(sql);
                int rc = IsWin
                    ? WinExec(db, bytes, IntPtr.Zero, IntPtr.Zero, out IntPtr err)
                    : UnixExec(db, bytes, IntPtr.Zero, IntPtr.Zero, out err);
                if (err != IntPtr.Zero)
                {
                    if (IsWin) WinFree(err);
                    else UnixFree(err);
                }
                return rc;
            }

            public static void ExecuteOrThrow(IntPtr db, string sql)
            {
                byte[] bytes = ToUtf8Z(sql);
                int rc = IsWin
                    ? WinExec(db, bytes, IntPtr.Zero, IntPtr.Zero, out IntPtr err)
                    : UnixExec(db, bytes, IntPtr.Zero, IntPtr.Zero, out err);
                if (rc != 0)
                {
                    string msg = ReadUtf8Ptr(err);
                    if (err != IntPtr.Zero)
                    {
                        if (IsWin) WinFree(err);
                        else UnixFree(err);
                    }
                    throw new InvalidOperationException($"SQLite error ({rc}): {msg}");
                }
            }

            public static bool TableExists(IntPtr db, string tableName)
            {
                string val = QuerySingleString(db, $"SELECT name FROM sqlite_master WHERE type='table' AND name={SqlStr(tableName)} LIMIT 1;");
                return !string.IsNullOrEmpty(val);
            }

            public static string QuerySingleString(IntPtr db, string sql)
            {
                byte[] bytes = ToUtf8Z(sql);
                IntPtr stmt;
                int rc = IsWin
                    ? WinPrepareV2(db, bytes, -1, out stmt, IntPtr.Zero)
                    : UnixPrepareV2(db, bytes, -1, out stmt, IntPtr.Zero);
                if (rc != 0 || stmt == IntPtr.Zero)
                    return null;

                try
                {
                    int stepRc = IsWin ? WinStep(stmt) : UnixStep(stmt);
                    if (stepRc != 100) // SQLITE_ROW
                        return null;
                    IntPtr textPtr = IsWin ? WinColumnText(stmt, 0) : UnixColumnText(stmt, 0);
                    return ReadUtf8Ptr(textPtr);
                }
                finally
                {
                    if (IsWin) WinFinalize(stmt);
                    else UnixFinalize(stmt);
                }
            }

            private static string ReadUtf8Ptr(IntPtr ptr)
            {
                if (ptr == IntPtr.Zero)
                    return null;

                int len = 0;
                while (Marshal.ReadByte(ptr, len) != 0)
                    len++;

                if (len == 0)
                    return string.Empty;

                byte[] buf = new byte[len];
                Marshal.Copy(ptr, buf, 0, len);
                return Encoding.UTF8.GetString(buf);
            }
        }
    }
}
