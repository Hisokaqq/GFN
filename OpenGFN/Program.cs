using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenGFN.Background;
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
            string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
            Console.Title = $"OpenGFN v{version}";

            string customAppsJsonPath = null;
            bool openSettingsOnly = false;

            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--apps-json" || args[i] == "-a") && i + 1 < args.Length)
                {
                    customAppsJsonPath = args[++i];
                }
                else if (args[i] == "--settings")
                {
                    openSettingsOnly = true;
                }
            }

            string baseDir = ResolveBaseDirectory();
            Logger.Initialize(baseDir);
            Settings.Load(baseDir);

            if (openSettingsOnly)
            {
                IntPtr settingsConsole = NativeMethods.GetConsoleWindow();
                if (settingsConsole != IntPtr.Zero)
                    NativeMethods.ShowWindow(settingsConsole, NativeMethods.SW_HIDE);

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SettingsForm(baseDir));
                return;
            }

            Console.WriteLine($"OpenGFN v{version} - Complete GeForce NOW Session Environment");
            Console.WriteLine($"Workspace: {baseDir}");
            Console.WriteLine();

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
                Logger.Warn("OpenGFN is already running in this session. Exiting...");
                await Task.Delay(2500);
                return;
            }

            SteamDetach.DisarmOverlay();
            SteamManager.ApplySteamInputPreference(Settings.Current.SteamInputEnabled);

            using (var cts = new CancellationTokenSource())
            using (var shortcutSync = new ShortcutSync(baseDir))
            using (var hotkeys = new HotkeyService())
            {
                // 1. Start low-level session keyboard shortcut service (Ctrl+F4, Ctrl+L, Ctrl+Tab, Ctrl+Win).
                hotkeys.Start();

                // 2. Fire-and-forget background services & guards:
                Task registryTask = Task.Run(() =>
                    AutoPersist.RunRegistrySyncAsync(
                        cts.Token,
                        baseDir,
                        Settings.Current.RegistryManifestUrl,
                        Settings.Current.RegistryBackupIntervalSeconds));

                Task customExplorerTask = Task.Run(() =>
                    DesktopManager.RunCustomExplorerCloserAsync(cts.Token));

                Task eacGuardTask = Task.Run(() =>
                    SessionGuard.RunEacBlockerAsync(cts.Token));

                Task brickGuardTask = Task.Run(() =>
                    SessionGuard.RunBrickPreventionAsync(cts.Token));

                Task dotNetTask = Task.Run(() =>
                    DotNetInstaller.EnsureRuntimesInstalledAsync(cts.Token));

                _ = Task.Run(() => NvidiaManager.ApplyMaxPerformanceProfile());

                // 3. Configure Game Save directory junctions on I:\
                Task gameSavesTask = GameSavesManager.SetupGameSavesAsync(
                    baseDir,
                    Settings.Current.GameSavesManifestUrl);

                // 4. Sync desktop shortcuts (.bak mode)
                shortcutSync.Start();

                // 5. Parallel installation of Desktop Shell, 14 Desktop Apps, and Silent Tools (pwsh, Open-Shell, SetUserFTA)
                Task desktopShellTask = DesktopManager.InstallAndStartDesktopShellAsync(
                    baseDir,
                    Settings.Current.DesktopManifestUrl,
                    cts.Token);

                Task<AppEntry> desktopAppsTask = AppInstaller.InstallAllAsync(
                    Path.Combine(baseDir, "PortableApps"),
                    Settings.Current.AppsManifestUrl,
                    customAppsJsonPath);

                Task silentAppsTask = SilentAppInstaller.InstallAndConfigureAsync(
                    baseDir,
                    Settings.Current.SilentAppsManifestUrl);

                await Task.WhenAll(gameSavesTask, desktopShellTask, desktopAppsTask, silentAppsTask);

                // 6. Configure 64-bit Steam (SalsaSteam) or revert to 32-bit Steam
                AppEntry salsaSteamEntry = await desktopAppsTask;
                await SalsaSteamManager.ConfigureAndStartAsync(baseDir, salsaSteamEntry);

                // 7. Create Settings & Steam shortcuts and apply wallpaper
                DesktopManager.CreateDesktopAndStartShortcuts(Assembly.GetExecutingAssembly().Location);
                await DesktopManager.ApplyWallpaperAsync(baseDir);

                // 8. Run user StartupBatch.bat and Jump Into Action target
                StartupRunner.RunIfEnabled(baseDir);
                await JumpIntoAction.RunIfConfiguredAsync();

                Logger.Success("OpenGFN setup complete. All apps and session services are active.");

                if (Settings.Current.AutoHideConsole)
                {
                    Logger.Info("Hiding console window (running silently in background)...");
                    await Task.Delay(1500);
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
                    Task.WhenAll(registryTask, customExplorerTask, eacGuardTask, brickGuardTask, dotNetTask),
                    Task.Delay(2000));
            }
        }

        private static string ResolveBaseDirectory()
        {
            if (Directory.Exists(@"I:\"))
                return @"I:\Apps\OpenGFN";

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenGFN");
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
            const string prompt = "Press DEL key for recovery mode";
            DateTime end = DateTime.UtcNow.AddSeconds(1.5);
            int step = 0;

            while (DateTime.UtcNow < end)
            {
                if (Console.KeyAvailable)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Delete)
                    {
                        Console.Write("\r" + new string(' ', 50) + "\r");
                        return true;
                    }
                }

                string dots = new string('.', (step++ % 3) + 1);
                Console.Write($"\r{prompt}{dots}   ");
                await Task.Delay(100);
            }

            Console.Write("\r" + new string(' ', 50) + "\r");
            return false;
        }

        private static bool TryAcquireSingleInstance()
        {
            try
            {
                _singleInstanceMutex = new Mutex(false, @"Local\OpenGFN_SingleInstance");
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
