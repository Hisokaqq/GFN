using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenGFN.AI;
using OpenGFN.Background;
using OpenGFN.Cloud;
using OpenGFN.Core;
using OpenGFN.Desktop;
using OpenGFN.Installers;
using OpenGFN.Nvidia;
using OpenGFN.Persistence;
using OpenGFN.Recovery;
using OpenGFN.Steam;

namespace OpenGFN
{
    internal static class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        static async Task Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            {
                string msg = e.ExceptionObject?.ToString() ?? "Unknown fatal exception";
                Logger.Error("FATAL UNHANDLED EXCEPTION: " + msg);
            };

            try
            {
                await RunMainAsync(args);
            }
            catch (Exception ex)
            {
                Logger.Error("Unhandled startup exception: " + ex);
                Console.WriteLine("Press any key to exit...");
                try { Console.ReadKey(true); } catch { }
            }
        }

        private static async Task RunMainAsync(string[] args)
        {
            string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.1.0";
            Console.Title = $"GFN Unchained v{version}";

            string customAppsJsonPath = null;
            bool openSettingsOnly = false;
            bool openLocalAiChat = false;
            bool runLocalAiMcp = false;
            bool shutdownSession = false;
            bool detachTrampoline = false;
            bool isDetached = false;

            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--apps-json" || args[i] == "-a") && i + 1 < args.Length)
                {
                    customAppsJsonPath = args[++i];
                }
                else if (args[i] == "--settings" || args[i] == "--hub")
                {
                    openSettingsOnly = true;
                }
                else if (args[i] == "--local-ai-chat")
                {
                    openLocalAiChat = true;
                }
                else if (args[i] == "--local-ai-mcp")
                {
                    runLocalAiMcp = true;
                }
                else if (args[i] == "--shutdown")
                {
                    shutdownSession = true;
                }
                else if (args[i] == "--detach-trampoline")
                {
                    detachTrampoline = true;
                }
                else if (args[i] == "--detached")
                {
                    isDetached = true;
                }
            }

            string selfExe = Assembly.GetExecutingAssembly().Location;
            if (detachTrampoline)
            {
                if (SteamDetach.LaunchDetachedSelf(selfExe, "--detached", args, Path.GetDirectoryName(selfExe), createNewConsole: true))
                    return;
            }

            string baseDir = ResolveAndMigrateWorkspace();
            Logger.Initialize(baseDir);
            Settings.Load(baseDir);
            ConfigureNetworking();

            if (shutdownSession)
            {
                IntPtr shutdownConsole = NativeMethods.GetConsoleWindow();
                if (shutdownConsole != IntPtr.Zero)
                    NativeMethods.ShowWindow(shutdownConsole, NativeMethods.SW_HIDE);
                NativeMethods.FreeConsole();

                await SessionShutdown.ExecuteAsync(baseDir, Settings.Current.RegistryManifestUrl);
                return;
            }

            if (openLocalAiChat)
            {
                IntPtr chatConsole = NativeMethods.GetConsoleWindow();
                if (chatConsole != IntPtr.Zero)
                    NativeMethods.ShowWindow(chatConsole, NativeMethods.SW_HIDE);
                NativeMethods.FreeConsole();

                await LocalAiManager.LaunchChatFromShortcutAsync(baseDir);
                return;
            }

            if (runLocalAiMcp)
            {
                IntPtr mcpConsole = NativeMethods.GetConsoleWindow();
                if (mcpConsole != IntPtr.Zero)
                    NativeMethods.ShowWindow(mcpConsole, NativeMethods.SW_HIDE);
                NativeMethods.FreeConsole();

                using (var mcpMutex = new Mutex(false, LocalAiMcpServer.McpMutexName, out bool createdNew))
                {
                    if (!createdNew)
                        return;

                    // Arm Ctrl+Alt+Esc Emergency Stop even if MCP server was launched standalone without main boot session
                    using (var emergencyHook = new HotkeyService(baseDir, emergencyStopOnly: true))
                    {
                        emergencyHook.Start();
                        int mcpPort = LocalAiManager.ClampMcpPort(Settings.Current.LocalAiMcpPort, Settings.Current.LocalAiPort);
                        using (var mcpServer = new LocalAiMcpServer(baseDir, mcpPort))
                        {
                            await mcpServer.RunUntilStoppedAsync();
                        }
                    }
                }
                return;
            }

            // Auto-load persisted custom-apps.json from GFN Unchained Hub if no CLI --apps-json was passed
            if (string.IsNullOrEmpty(customAppsJsonPath))
            {
                string hubCustomApps = Path.Combine(baseDir, "custom-apps.json");
                if (File.Exists(hubCustomApps))
                    customAppsJsonPath = hubCustomApps;
            }

            if (openSettingsOnly)
            {
                IntPtr settingsConsole = NativeMethods.GetConsoleWindow();
                if (settingsConsole != IntPtr.Zero)
                    NativeMethods.ShowWindow(settingsConsole, NativeMethods.SW_HIDE);
                NativeMethods.FreeConsole();

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SettingsForm(baseDir));
                return;
            }

            // Detach completely from Steam's process tree, job object, and GameOverlayRenderer64.dll
            // so Steam automatically marks cr4ckr as closed instead of "Running" forever.
            if (!isDetached && !detachTrampoline && SteamDetach.IsRunningUnderSteam())
            {
                SteamDetach.DisarmOverlay();
                if (SteamDetach.LaunchDetachedSelf(selfExe, "--detach-trampoline", args, Path.GetDirectoryName(selfExe), createNewConsole: false))
                {
                    Logger.Info("Detached from Steam (cr4ckr will close automatically in Steam).");
                    return;
                }
                Logger.Warn("Steam self-detach failed; continuing boot in current process.");
            }

            PrintBanner(version, baseDir);

            if (!Directory.Exists(@"C:\Asgard"))
            {
                Logger.Warn("C:\\Asgard not found (not running inside GeForce NOW). Continuing in standalone mode...");
            }

            ConfigureNetworking();

            if (await PromptRecoveryAsync())
            {
                await RecoveryMode.ShowAsync(baseDir);
            }

            if (!TryAcquireSingleInstance())
            {
                Logger.Warn("GFN Unchained is already running in this session. Exiting...");
                await Task.Delay(2500);
                return;
            }

            Logger.WriteSessionHeader(version);
            BootProfiler.Reset();

            SteamDetach.DisarmOverlay();
            SteamManager.ApplySteamInputPreference(Settings.Current.SteamInputEnabled);

            using (var cts = new CancellationTokenSource())
            using (var shortcutSync = new ShortcutSync(baseDir))
            using (var hotkeys = new HotkeyService(baseDir))
            {
                // 0. Optional Google Drive boot restore (pulls newer/missing saves & configs before registry/shortcut restore)
                if (Settings.Current.GoogleDriveRestoreOnBoot && GoogleDriveAuth.IsConnected(baseDir))
                {
                    await BootProfiler.TimeStageAsync("Google Drive Boot Restore", async () =>
                    {
                        try
                        {
                            using (var restoreCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                            {
                                restoreCts.CancelAfter(TimeSpan.FromSeconds(30));
                                RestoreRunResult restored = await GoogleDriveBackupService.RestoreAsync(
                                    baseDir, onlyIfMissingOrOlder: true, restoreCts.Token);
                                if (restored.RestoredFiles > 0)
                                    Settings.Load(baseDir);
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"Google Drive boot restore skipped: {ex.Message}");
                        }
                    });
                }

                // 1. Start low-level session keyboard shortcut service (Alt+Tab, Ctrl+Tab, Ctrl+F4, Ctrl+L, Ctrl+Win).
                hotkeys.Start();

                // 2. Fire-and-forget background services & guards:
                var initialRegistryRestored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task registryTask = Task.Run(() =>
                    AutoPersist.RunRegistrySyncAsync(
                        cts.Token,
                        baseDir,
                        Settings.Current.RegistryManifestUrl,
                        Settings.Current.RegistryBackupIntervalSeconds,
                        initialRegistryRestored));

                Task googleDriveBackupTask = Task.Run(() =>
                    GoogleDriveBackupService.RunAutoBackupLoopAsync(baseDir, cts.Token));

                Task geminiCredSyncTask = Task.Run(() =>
                    GeminiPersistenceManager.RunCredentialSyncLoopAsync(baseDir, cts.Token));

                Task customExplorerTask = Task.Run(() =>
                    DesktopManager.RunCustomExplorerCloserAsync(cts.Token));

                Task eacGuardTask = Task.Run(() =>
                    SessionGuard.RunEacBlockerAsync(cts.Token));

                Task brickGuardTask = Task.Run(() =>
                    SessionGuard.RunBrickPreventionAsync(cts.Token));

                Task dotNetTask = Task.Run(() =>
                    DotNetInstaller.EnsureRuntimesInstalledAsync(cts.Token));

                _ = Task.Run(() => NvidiaManager.ApplyMaxPerformanceProfile());

                // 3. Configure Game Save & Antigravity/Gemini directory junctions + saved login credentials + GEMINI_API_KEY
                BootProfiler.TimeStage("Antigravity / Gemini Persistence", () =>
                {
                    GeminiPersistenceManager.SetupGeminiJunction(baseDir);
                    GeminiPersistenceManager.RestorePersistedCredentials(baseDir);
                    GeminiPersistenceManager.ApplyGeminiApiKey(Settings.Current.GeminiApiKey, baseDir);
                });

                Task gameSavesTask = BootProfiler.TimeStageAsync("Game Saves Junctions", () =>
                    GameSavesManager.SetupGameSavesAsync(
                        baseDir,
                        Settings.Current.GameSavesManifestUrl));

                // 4. Sync desktop shortcuts (.bak mode)
                BootProfiler.TimeStage("Desktop Shortcut Sync", () => shortcutSync.Start());

                // 5. Parallel installation of Desktop Shell, Desktop Apps, and Silent Tools (pwsh)
                Task desktopShellTask = BootProfiler.TimeStageAsync("Desktop Shell (WinXShell)", () =>
                    DesktopManager.InstallAndStartDesktopShellAsync(
                        baseDir,
                        Settings.Current.DesktopManifestUrl,
                        cts.Token));

                Task<AppEntry> desktopAppsTask = BootProfiler.TimeStageAsync("Desktop Apps (PortableApps)", () =>
                    AppInstaller.InstallAllAsync(
                        Path.Combine(baseDir, "PortableApps"),
                        Settings.Current.AppsManifestUrl,
                        customAppsJsonPath));

                Task silentAppsTask = BootProfiler.TimeStageAsync("Silent Tools (pwsh/Open-Shell)", () =>
                    SilentAppInstaller.InstallAndConfigureAsync(
                        baseDir,
                        Settings.Current.SilentAppsManifestUrl));

                await Task.WhenAll(gameSavesTask, desktopShellTask, desktopAppsTask, silentAppsTask);

                // 5a. Sync compact live GFN VM & project context for Antigravity (~/.gemini/GEMINI.md + global rule)
                VmContextManager.SyncAntigravityContext(baseDir, Settings.Current);

                // 5b. Wait briefly for initial registry restore and Explorer taskbar so Open-Shell
                // and Waterfox default browser / file associations apply cleanly without getting overwritten.
                await BootProfiler.TimeStageAsync("Open-Shell & Default Browser Setup", async () =>
                {
                    await Task.WhenAny(initialRegistryRestored.Task, Task.Delay(5000, cts.Token));
                    SilentAppInstaller.ApplyUserFileAssociations(baseDir, Path.Combine(baseDir, "SilentApps"));
                    DateTime shellDeadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < shellDeadline && !DesktopManager.IsDesktopAvailable() && !cts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(250, cts.Token);
                    }
                    SilentAppInstaller.ConfigureAndStartOpenShell(baseDir, Assembly.GetExecutingAssembly().Location);
                });

                // 6. Configure 64-bit Steam or revert to 32-bit Steam
                AppEntry steam64Entry = await desktopAppsTask;
                await BootProfiler.TimeStageAsync("Steam Configuration", () =>
                    SalsaSteamManager.ConfigureAndStartAsync(baseDir, steam64Entry));

                // 7. Create GFN Unchained Hub & Steam shortcuts, persist repaired shortcuts, refresh shell icons, and apply signature wallpaper
                await BootProfiler.TimeStageAsync("Shortcuts & Wallpaper", async () =>
                {
                    DesktopManager.CreateDesktopAndStartShortcuts(Assembly.GetExecutingAssembly().Location);
                    shortcutSync.SyncDesktopNow();
                    NativeMethods.RefreshShellIcons();
                    await DesktopManager.ApplyWallpaperAsync(baseDir, cts.Token);
                });

                // 8. Clean up retired models on I:\, run user StartupBatch.bat, optional Local AI auto-start, and Jump Into Action target
                await BootProfiler.TimeStageAsync("Startup Batch & Auto-Launch", async () =>
                {
                    try
                    {
                        string keepModel = LocalAiManager.ResolveModelPath(baseDir, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl);
                        string keepMmproj = LocalAiManager.ResolveMmprojPath(baseDir, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl, Settings.Current.LocalAiMmprojUrl);
                        string keepMtp = LocalAiManager.ResolveMtpPath(baseDir, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl, Settings.Current.LocalAiMtpUrl);
                        LocalAiManager.CleanupOldUnusedModels(baseDir, keepModel, keepMmproj, keepMtp);
                    }
                    catch { }

                    if (LocalAiManager.ShouldAutoStartOnBoot(baseDir, Settings.Current))
                    {
                        try
                        {
                            LocalAiManager.StartServer(baseDir, Settings.Current);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"Local AI auto-start skipped: {ex.Message}");
                        }
                    }

                    StartupRunner.RunIfEnabled(baseDir);
                    await JumpIntoAction.RunIfConfiguredAsync();
                });

                Logger.Success("GFN Unchained is ready. All apps and background services are active.");
                BootProfiler.LogSummary(baseDir);

                if (Settings.Current.AutoHideConsole)
                {
                    Logger.Info("Stealth Boot active: hiding console window (check Hub -> View Session Log anytime)...");
                    await Task.Delay(2500);
                    IntPtr consoleHwnd = NativeMethods.GetConsoleWindow();
                    if (consoleHwnd != IntPtr.Zero)
                        NativeMethods.ShowWindow(consoleHwnd, NativeMethods.SW_HIDE);
                }
                else
                {
                    Console.WriteLine("Press Ctrl+C or close this window to stop background persistence.");
                }

                var exitEvent = new ManualResetEventSlim(false);
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    cts.Cancel();
                    exitEvent.Set();
                };

                exitEvent.Wait();
                await Task.WhenAny(
                    Task.WhenAll(registryTask, googleDriveBackupTask, geminiCredSyncTask, customExplorerTask, eacGuardTask, brickGuardTask, dotNetTask),
                    Task.Delay(2000));
            }
        }

        private static void PrintBanner(string version, string baseDir)
        {
            ConsoleColor prev = Console.ForegroundColor;
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("================================================================");
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"   GFN UNCHAINED v{version}  |  Cloud Desktop & Persistence Engine");
            Console.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine("   Created by Hisokaqq    |  https://github.com/Hisokaqq/GFN");
            Console.WriteLine($"   Workspace: {baseDir}");
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("================================================================");
            Console.ForegroundColor = prev;
            Console.WriteLine();
        }

        public static string ResolveAndMigrateWorkspace(string driveRootOverride = null)
        {
            string root = driveRootOverride;
            if (string.IsNullOrEmpty(root))
            {
                if (Directory.Exists(@"I:\"))
                    root = @"I:\Apps";
                else
                    return Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GFNUnchained");
            }

            string targetDir = Path.Combine(root, "GFNUnchained");
            string legacyDir = Path.Combine(root, "OpenGFN");

            if (!Directory.Exists(targetDir) && Directory.Exists(legacyDir))
            {
                MigrateLegacyWorkspaceSafe(legacyDir, targetDir);
            }

            Directory.CreateDirectory(targetDir);
            return targetDir;
        }

        /// <summary>
        /// Lock-safe migration from I:\Apps\OpenGFN -> I:\Apps\GFNUnchained
        /// (works even while OpenGFN.exe is executing from I:\Apps\OpenGFN).
        /// </summary>
        public static void MigrateLegacyWorkspaceSafe(string legacyDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);

            string[] subDirsToMigrate =
            {
                "PortableApps",
                "SilentApps",
                "Zxplorer",
                "RegistryBackups",
                "CustomRegistry",
                "Game Saves",
                "Gemini",
                "LocalAI",
                "DesktopShortcuts",
                "BackupShortcuts"
            };

            foreach (string sub in subDirsToMigrate)
            {
                string src = Path.Combine(legacyDir, sub);
                string dst = Path.Combine(targetDir, sub);
                if (!Directory.Exists(src) || Directory.Exists(dst))
                    continue;

                try
                {
                    Directory.Move(src, dst);
                }
                catch
                {
                    // Fallback copy if a subfolder handle is held open
                    CopyDirectoryRecursive(src, dst);
                }
            }

            // Purge retired shortcut names from migrated DesktopShortcuts store
            string migratedShortcuts = Path.Combine(targetDir, "DesktopShortcuts");
            if (Directory.Exists(migratedShortcuts))
            {
                string[] retiredBaks =
                {
                    "OpenGFN Settings.lnk.bak",
                    "SalsaSteam 64-bit.lnk.bak",
                    "Heroic Launcher Epic Games Alternative.lnk.bak"
                };
                foreach (string r in retiredBaks)
                {
                    string p = Path.Combine(migratedShortcuts, r);
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            }

            string[] filesToCopy = { "settings.json", "StartupBatch.bat", "custom-apps.json" };
            foreach (string f in filesToCopy)
            {
                string srcFile = Path.Combine(legacyDir, f);
                string dstFile = Path.Combine(targetDir, f);
                if (File.Exists(srcFile) && !File.Exists(dstFile))
                {
                    try { File.Copy(srcFile, dstFile); } catch { }
                }
            }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                try { File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true); } catch { }
            }
            foreach (string sub in Directory.GetDirectories(sourceDir))
            {
                CopyDirectoryRecursive(sub, Path.Combine(targetDir, Path.GetFileName(sub)));
            }
        }

        private static void ConfigureNetworking()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
        }

        private static async Task<bool> PromptRecoveryAsync()
        {
            const string prompt = "Press DEL key for GFN Unchained Recovery";
            DateTime end = DateTime.UtcNow.AddSeconds(1.5);
            int step = 0;

            while (DateTime.UtcNow < end)
            {
                if (Console.KeyAvailable)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Delete)
                    {
                        Console.Write("\r" + new string(' ', 56) + "\r");
                        return true;
                    }
                }

                string dots = new string('.', (step++ % 3) + 1);
                Console.Write($"\r{prompt}{dots}   ");
                await Task.Delay(100);
            }

            Console.Write("\r" + new string(' ', 56) + "\r");
            return false;
        }

        private static bool TryAcquireSingleInstance()
        {
            try
            {
                _singleInstanceMutex = new Mutex(false, @"Local\GFNUnchained_SingleInstance");
                return _singleInstanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
            catch
            {
                return true;
            }
        }
    }
}
