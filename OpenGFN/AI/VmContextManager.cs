using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using OpenGFN.Cloud;
using OpenGFN.Core;
using OpenGFN.Persistence;

namespace OpenGFN.AI
{
    /// <summary>
    /// Generates and syncs a compact, zero-bloat GFN VM &amp; project operations context for BOTH:
    /// 1. Antigravity / Gemini CLI (%USERPROFILE%\.gemini\GEMINI.md &amp; config\rules\gfn-vm-context.md)
    /// 2. Local AI (Cherry Studio assistant prompt + LocalAiMcpServer instructions &amp; launch_app discovery)
    /// </summary>
    internal static class VmContextManager
    {
        public const string RepoUrl = "https://github.com/Hisokaqq/GFN";
        public const string ReleasesUrl = "https://github.com/Hisokaqq/GFN/releases/latest";

        public const string ManagedBlockStart = "<!-- GFN-UNCHAINED-VM-CONTEXT:START -->";
        public const string ManagedBlockEnd = "<!-- GFN-UNCHAINED-VM-CONTEXT:END -->";
        public const string LocalAiContextHeader = "[GFN VM Context]";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public static string GetGeminiMdPath(string baseDirectory) =>
            Path.Combine(GeminiPersistenceManager.GetPersistedGeminiDir(baseDirectory), "GEMINI.md");

        public static string GetAntigravityGlobalRulePath(string baseDirectory) =>
            Path.Combine(GeminiPersistenceManager.GetPersistedGeminiDir(baseDirectory), "config", "rules", "gfn-vm-context.md");

        /// <summary>
        /// Scans I:\Apps\GFNUnchained\PortableApps\, SilentApps\, LocalAI\ChatApp\, and standard VM paths
        /// to build a live map of installed portable apps (App Name -> Executable Path).
        /// </summary>
        public static Dictionary<string, string> DiscoverInstalledApps(string baseDirectory)
        {
            var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return apps;

            // 1. Key known binaries first
            string waterfox = GoogleDriveAuth.FindWaterfoxExecutable(baseDirectory);
            if (!string.IsNullOrEmpty(waterfox))
                apps["Waterfox"] = waterfox;

            string pwsh = LocalAiMcpServer.FindPortablePwshExe(baseDirectory);
            if (!string.IsNullOrEmpty(pwsh))
                apps["PowerShell 7 (pwsh)"] = pwsh;

            string aria2 = Path.Combine(baseDirectory, "SilentApps", "Aria2", "aria2c.exe");
            if (File.Exists(aria2))
                apps["aria2 (aria2c)"] = aria2;

            string agy = GeminiPersistenceManager.FindAntigravityCliExe(baseDirectory);
            if (!string.IsNullOrEmpty(agy))
                apps["Antigravity CLI (agy)"] = agy;

            if (CherryStudioConfigurator.IsChatAppInstalled(baseDirectory))
                apps["Cherry Studio"] = CherryStudioConfigurator.GetChatAppExePath(baseDirectory);

            // 2. Scan PortableApps subfolders (compact: pick main .exe per folder, skip uninstallers/updaters)
            string portableRoot = Path.Combine(baseDirectory, "PortableApps");
            if (Directory.Exists(portableRoot))
            {
                try
                {
                    foreach (string dir in Directory.GetDirectories(portableRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        string folderName = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(folderName) || apps.ContainsKey(folderName))
                            continue;

                        string exe = PickPrimaryExecutable(dir, folderName);
                        if (!string.IsNullOrEmpty(exe))
                            apps[folderName] = exe;
                    }
                }
                catch { }
            }

            // 3. Steam (standard GFN install path)
            string steamExe = @"C:\Program Files (x86)\Steam\steam.exe";
            if (File.Exists(steamExe) && !apps.ContainsKey("Steam"))
                apps["Steam"] = steamExe;

            return apps;
        }

        private static string PickPrimaryExecutable(string folderPath, string folderName)
        {
            try
            {
                string[] exes = Directory.GetFiles(folderPath, "*.exe", SearchOption.TopDirectoryOnly);
                if (exes.Length == 0)
                    exes = Directory.GetFiles(folderPath, "*.exe", SearchOption.AllDirectories);

                var candidates = exes
                    .Where(p =>
                    {
                        string fn = Path.GetFileName(p);
                        return fn.IndexOf("unins", StringComparison.OrdinalIgnoreCase) < 0 &&
                               fn.IndexOf("updater", StringComparison.OrdinalIgnoreCase) < 0 &&
                               fn.IndexOf("crash", StringComparison.OrdinalIgnoreCase) < 0 &&
                               fn.IndexOf("helper", StringComparison.OrdinalIgnoreCase) < 0 &&
                               fn.IndexOf("redist", StringComparison.OrdinalIgnoreCase) < 0;
                    })
                    .ToList();

                if (candidates.Count == 0)
                    return null;

                string normalizedFolder = folderName.Replace(" ", string.Empty).Replace("-", string.Empty);
                string exact = candidates.FirstOrDefault(p =>
                {
                    string stem = Path.GetFileNameWithoutExtension(p).Replace(" ", string.Empty).Replace("-", string.Empty);
                    return string.Equals(stem, normalizedFolder, StringComparison.OrdinalIgnoreCase) ||
                           stem.IndexOf(normalizedFolder, StringComparison.OrdinalIgnoreCase) >= 0 ||
                           normalizedFolder.IndexOf(stem, StringComparison.OrdinalIgnoreCase) >= 0;
                });

                return exact ?? candidates.OrderBy(p => p.Length).First();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Resolves an app query ("waterfox", "browser", "notepad++", "explorer++", "steam", "cherry", "agy",
        /// or a direct .exe path) to the actual installed executable path on the GFN VM.
        /// </summary>
        public static string ResolveAppExecutable(string baseDirectory, string appQuery)
        {
            if (string.IsNullOrWhiteSpace(appQuery))
                return null;

            string query = Environment.ExpandEnvironmentVariables(appQuery.Trim().Trim('"'));
            if (File.Exists(query))
                return query;

            Dictionary<string, string> apps = DiscoverInstalledApps(baseDirectory);
            string qLower = query.ToLowerInvariant();
            if (qLower.EndsWith(".exe", StringComparison.Ordinal))
                qLower = qLower.Substring(0, qLower.Length - 4);

            // Common aliases
            if (qLower == "browser" || qLower == "web" || qLower == "firefox" || qLower == "waterfox")
            {
                if (apps.TryGetValue("Waterfox", out string wf))
                    return wf;
            }
            if (qLower == "files" || qLower == "explorer" || qLower == "explorer++" || qLower == "filemanager")
            {
                var exp = apps.FirstOrDefault(kv => kv.Key.IndexOf("explorer", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrEmpty(exp.Value))
                    return exp.Value;
            }
            if (qLower == "notepad" || qLower == "notepad++" || qLower == "editor")
            {
                var np = apps.FirstOrDefault(kv => kv.Key.IndexOf("notepad", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrEmpty(np.Value))
                    return np.Value;
            }
            if (qLower == "pwsh" || qLower == "powershell" || qLower == "terminal" || qLower == "shell")
            {
                if (apps.TryGetValue("PowerShell 7 (pwsh)", out string pw))
                    return pw;
            }
            if (qLower == "agy" || qLower == "antigravity" || qLower == "gemini")
            {
                if (apps.TryGetValue("Antigravity CLI (agy)", out string agy))
                    return agy;
            }
            if (qLower == "cherry" || qLower == "cherrystudio" || qLower == "cherry studio")
            {
                if (apps.TryGetValue("Cherry Studio", out string cs))
                    return cs;
            }

            // Exact or substring match against discovered app names or exe filenames
            foreach (var kv in apps)
            {
                if (string.Equals(kv.Key, query, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileNameWithoutExtension(kv.Value), qLower, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }

            foreach (var kv in apps)
            {
                if (kv.Key.IndexOf(qLower, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    Path.GetFileNameWithoutExtension(kv.Value).IndexOf(qLower, StringComparison.OrdinalIgnoreCase) >= 0)
                    return kv.Value;
            }

            return null;
        }

        public static ProcessStartInfo BuildLaunchAppStartInfo(string exePath, string url = null, string arguments = null)
        {
            string args = (arguments ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(url))
            {
                string quotedUrl = "\"" + url.Trim().Replace("\"", "\\\"") + "\"";
                args = string.IsNullOrEmpty(args) ? quotedUrl : args + " " + quotedUrl;
            }

            return new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            };
        }

        /// <summary>
        /// Compact, non-bloated Markdown briefing written to Antigravity's global rules
        /// (~/.gemini/GEMINI.md and ~/.gemini/config/rules/gfn-vm-context.md).
        /// </summary>
        public static string BuildAntigravityContextMarkdown(string baseDirectory, Settings settings = null)
        {
            Settings s = settings ?? Settings.Current ?? new Settings();
            int apiPort = LocalAiManager.ClampPort(s.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(s.LocalAiMcpPort, apiPort);
            string modelPath = LocalAiManager.ResolveModelPath(baseDirectory, s.LocalAiModelPath, s.LocalAiModelUrl);
            string modelAlias = LocalAiManager.DeriveModelAlias(modelPath);
            Dictionary<string, string> apps = DiscoverInstalledApps(baseDirectory);

            var sb = new StringBuilder();
            sb.AppendLine("# GFN Unchained — Live VM Context");
            sb.AppendLine();
            sb.AppendLine("- **Environment:** NVIDIA GeForce NOW Windows x64 VM, standard non-admin `kiosk` user (no UAC/HKLM; kernel anti-cheat like EAC/BattlEye unavailable).");
            sb.AppendLine($"- **Project & Deploy:** GFN Unchained — Repo: {RepoUrl} | Releases: {ReleasesUrl} (`cr4ckr` auto-updates from `main`).");
            sb.AppendLine($"- **Workspace:** `{baseDirectory}` (log: `{Path.Combine(baseDirectory, "gfn-unchained.log")}`).");
            sb.AppendLine("- **Persistence:** `I:\\`, `%USERPROFILE%\\Documents`, `%USERPROFILE%\\AppData`, `%USERPROFILE%\\Saved Games`, `%USERPROFILE%\\.gemini` (junction -> `I:\\Apps\\GFNUnchained\\Gemini`), and `C:\\Users\\Public\\Documents` (junction -> `Game Saves\\`) persist across sessions. Most other `C:\\` paths reset on reboot. Always close via **Start -> Shutdown Session** (`GFNUnchained.exe --shutdown`).");
            sb.AppendLine("- **Blocked Inbox Binaries (AppLocker/GPO):** Never run `powershell.exe`, `notepad.exe`, or `explorer.exe` folder browsing. Always use portable `pwsh.exe`, **Notepad++**, **Explorer++**, and **Waterfox**.");
            sb.AppendLine($"- **Local AI:** `http://127.0.0.1:{apiPort}/v1` (model: `{modelAlias}`), Desktop/PC MCP: `http://127.0.0.1:{mcpPort}/mcp` (Emergency Stop: `Ctrl+Alt+Esc`).");

            if (apps.Count > 0)
            {
                sb.AppendLine("- **Installed Portable Apps:**");
                foreach (var kv in apps.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(20))
                {
                    sb.AppendLine($"  - {kv.Key}: `{kv.Value}`");
                }
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Ultra-compact operational briefing (~180 tokens) injected into Local AI (Cherry Studio assistant prompt
        /// and MCP initialize instructions) so it immediately knows where Waterfox, portable apps, and project links live.
        /// </summary>
        public static string BuildLocalAiContextBlock(string baseDirectory, Settings settings = null)
        {
            Settings s = settings ?? Settings.Current ?? new Settings();
            int apiPort = LocalAiManager.ClampPort(s.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(s.LocalAiMcpPort, apiPort);
            Dictionary<string, string> apps = DiscoverInstalledApps(baseDirectory);

            var sb = new StringBuilder();
            sb.AppendLine(LocalAiContextHeader);
            sb.AppendLine($"- Host: GeForce NOW Windows x64 VM (non-admin kiosk user; workspace `{baseDirectory}`; project: {RepoUrl}).");
            sb.AppendLine("- Persistence: `I:\\`, Documents, AppData, Saved Games persist across sessions; most other `C:\\` paths reset. Shutdown via `GFNUnchained.exe --shutdown`.");
            sb.AppendLine("- Blocked Windows binaries: never use `powershell.exe`, `notepad.exe`, or `explorer.exe` browsing. Use portable `pwsh.exe`, Notepad++, Explorer++, and Waterfox.");
            sb.AppendLine($"- Tools: Use `launch_app` (with optional `url`) for apps/browsers, `download_file` to save binaries, and `get_ui_tree` before clicking (auto OCR+Vision). API `:{apiPort}/v1`, MCP `:{mcpPort}/mcp`, Stop `Ctrl+Alt+Esc`.");
            sb.AppendLine("- VERIFY: Never fake actions, never write `.txt` guides instead of doing the task, and never claim a download/click succeeded without verifying on disk or UI. If login/CAPTCHA blocks you, stop and tell the user.");

            if (apps.Count > 0)
            {
                string summary = string.Join(", ", apps.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(16)
                    .Select(kv => $"{kv.Key} (`{kv.Value}`)"));
                sb.AppendLine($"- Installed apps: {summary}.");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Writes/updates the managed GFN VM context block in:
        /// 1. I:\Apps\GFNUnchained\Gemini\GEMINI.md (preserving any custom user instructions outside markers)
        /// 2. I:\Apps\GFNUnchained\Gemini\config\rules\gfn-vm-context.md (always_on Antigravity global rule)
        /// Always writes UTF-8 without BOM.
        /// </summary>
        public static void SyncAntigravityContext(string baseDirectory, Settings settings = null)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                return;

            try
            {
                string body = BuildAntigravityContextMarkdown(baseDirectory, settings);

                // 1. Update managed block inside ~/.gemini/GEMINI.md without wiping user-authored content
                string geminiMdPath = GetGeminiMdPath(baseDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(geminiMdPath));

                string managedSection = ManagedBlockStart + "\n" + body + "\n" + ManagedBlockEnd;
                string finalGeminiMd;

                if (File.Exists(geminiMdPath))
                {
                    string existing = File.ReadAllText(geminiMdPath, Encoding.UTF8);
                    int startIdx = existing.IndexOf(ManagedBlockStart, StringComparison.Ordinal);
                    int endIdx = existing.IndexOf(ManagedBlockEnd, StringComparison.Ordinal);
                    if (startIdx >= 0 && endIdx > startIdx)
                    {
                        int afterEnd = endIdx + ManagedBlockEnd.Length;
                        finalGeminiMd = existing.Substring(0, startIdx) + managedSection + existing.Substring(afterEnd);
                    }
                    else if (string.IsNullOrWhiteSpace(existing))
                    {
                        finalGeminiMd = managedSection + "\n";
                    }
                    else
                    {
                        finalGeminiMd = existing.TrimEnd() + "\n\n" + managedSection + "\n";
                    }
                }
                else
                {
                    finalGeminiMd = managedSection + "\n";
                }

                WriteUtf8NoBomAtomic(geminiMdPath, finalGeminiMd);

                // 2. Write Antigravity global always_on rule (~/.gemini/config/rules/gfn-vm-context.md)
                string rulePath = GetAntigravityGlobalRulePath(baseDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(rulePath));
                string ruleContent =
                    "---\n" +
                    "trigger: always_on\n" +
                    "description: Live GeForce NOW VM environment, persistence rules, project links, and installed portable app paths.\n" +
                    "---\n\n" +
                    body + "\n";
                WriteUtf8NoBomAtomic(rulePath, ruleContent);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not sync Antigravity/Gemini VM context: {ex.Message}");
            }
        }

        private static void WriteUtf8NoBomAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content ?? string.Empty, Utf8NoBom);
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }
    }
}
