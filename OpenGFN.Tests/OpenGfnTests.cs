using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenGFN.AI;
using OpenGFN.Background;
using OpenGFN.Cloud;
using OpenGFN.Core;
using OpenGFN.Desktop;
using OpenGFN.Installers;
using OpenGFN.Nvidia;
using OpenGFN.Persistence;
using OpenGFN.Steam;
using OpenGFN.Updater;
using Xunit;

namespace OpenGFN.Tests
{
    public sealed class OpenGfnTests : IDisposable
    {
        private readonly string _tempRoot;

        public OpenGfnTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "OpenGFN_Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            Logger.Initialize(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
            }
        }

        [Fact]
        public void SteamDetach_DetectsHookLengthsAndPeFileRanges()
        {
            Assert.Equal(5, SteamDetach.HookLength(new byte[] { 0xE9, 1, 2, 3, 4, 0 }));
            Assert.Equal(6, SteamDetach.HookLength(new byte[] { 0xFF, 0x25, 1, 2, 3, 4 }));
            Assert.Equal(12, SteamDetach.HookLength(new byte[] { 0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xE0 }));
            Assert.Equal(14, SteamDetach.HookLength(new byte[] { 0xFF, 0x25, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }));

            // ReadPeFileRangeByRva against compiled OpenGFN.exe on disk
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            string exePath = Path.Combine(repoRoot, "dist", "OpenGFN.exe");
            if (File.Exists(exePath))
            {
                byte[] peBytes = File.ReadAllBytes(exePath);
                byte[] slice = SteamDetach.ReadPeFileRangeByRva(peBytes, 0x2000, 16);
                Assert.NotNull(slice);
                Assert.Equal(16, slice.Length);
            }
        }

        [Fact]
        public void SteamDetach_DetectsSteamVariablesAndPaths()
        {
            Assert.True(SteamDetach.IsSteamVariable("SteamAppId"));
            Assert.True(SteamDetach.IsSteamVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH"));
            Assert.True(SteamDetach.IsSteamVariable("LD_PRELOAD"));
            Assert.True(SteamDetach.IsSteamVariable("FOSSILIZE_DUMP_PATH"));
            Assert.True(SteamDetach.IsSteamVariable("__GL_SHADER_DISK_CACHE_PATH"));
            Assert.True(SteamDetach.IsSteamVariable("DXVK_STATE_CACHE_PATH"));
            Assert.True(SteamDetach.IsSteamVariable("SDL_GAMECONTROLLER_ALLOW_STEAM_VIRTUAL_GAMEPAD"));
            Assert.False(SteamDetach.IsSteamVariable("DOTNET_ROOT"));
            Assert.False(SteamDetach.IsSteamVariable("USERPROFILE"));

            Assert.True(SteamDetach.ValuePointsAtSteam(@"C:\Program Files (x86)\Steam\GameOverlayRenderer64.dll"));
            Assert.True(SteamDetach.ValuePointsAtSteam("/home/kiosk/.steam/root"));
            Assert.False(SteamDetach.ValuePointsAtSteam(@"I:\Apps\OpenGFN"));
        }

        [Fact]
        public void SteamDetach_CleanPathAndApplyCleanEnvironment_PreservesHostProcessEnv()
        {
            const string testVar = "STEAM_TEST_HOST_PRESERVE";
            Environment.SetEnvironmentVariable(testVar, "keep_in_host");

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true
                };
                psi.EnvironmentVariables["SteamAppId"] = "12345";
                psi.EnvironmentVariables["CUSTOM_OVERLAY"] = @"C:\Program Files (x86)\Steam\overlay.dll";
                psi.EnvironmentVariables["SAFE_VAR"] = @"I:\Apps\OpenGFN";
                psi.EnvironmentVariables["PATH"] =
                    @"C:\Windows\System32;C:\Program Files (x86)\Steam;I:\Apps\Tools;C:\Valve\bin";

                SteamDetach.ApplyCleanEnvironment(psi);

                Assert.False(psi.UseShellExecute);
                Assert.False(psi.EnvironmentVariables.ContainsKey("SteamAppId"));
                Assert.False(psi.EnvironmentVariables.ContainsKey("CUSTOM_OVERLAY"));
                Assert.False(psi.EnvironmentVariables.ContainsKey(testVar));
                Assert.Equal(@"I:\Apps\OpenGFN", psi.EnvironmentVariables["SAFE_VAR"]);
                Assert.Equal(@"C:\Windows\System32;I:\Apps\Tools", psi.EnvironmentVariables["PATH"]);
                Assert.Equal("keep_in_host", Environment.GetEnvironmentVariable(testVar));
            }
            finally
            {
                Environment.SetEnvironmentVariable(testVar, null);
            }
        }

        [Fact]
        public void Settings_LegacyJsonWithoutAutoHide_UpgradesToTrueAndRespectsLaterOptOut()
        {
            string dir = Path.Combine(_tempRoot, "LegacySettingsUpgrade");
            Directory.CreateDirectory(dir);
            // Simulate a v1.0.2 settings.json that had no autoHideConsole or schemaVersion field
            File.WriteAllText(
                Path.Combine(dir, "settings.json"),
                "{\"runStartupBatch\":false,\"steamInputEnabled\":true,\"bingWallpaper\":false}");

            Settings.Load(dir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.True(Settings.Current.AutoHideConsole);
            Assert.True(Settings.Current.SessionHotkeysEnabled);
            Assert.True(Settings.Current.InstallDotNetRuntimes);
            Assert.True(Settings.Current.EnableNvapiMaxPerf);
            Assert.True(Settings.Current.SteamInputEnabled);
            Assert.True(Settings.Current.GoogleDriveAutoBackupEnabled);
            Assert.True(Settings.Current.LocalAiPcToolsEnabled);
            Assert.True(Settings.Current.LocalAiDesktopControlEnabled);
            Assert.False(Settings.Current.LocalAiDesktopControlFullAuto);
            Assert.Equal(8095, Settings.Current.LocalAiMcpPort);
            Assert.Equal(5, Settings.Current.GoogleDriveBackupIntervalMinutes);
            Assert.Equal(5, Settings.Current.GoogleDriveSnapshotsToKeep);
            Assert.Equal(4, Settings.Current.GoogleDriveExtraFolders.Count);

            // Once upgraded to schema v3, explicit user opt-outs MUST persist
            Settings.Current.AutoHideConsole = false;
            Settings.Current.GoogleDriveAutoBackupEnabled = false;
            Settings.Save();
            Settings.Load(dir);
            Assert.False(Settings.Current.AutoHideConsole);
            Assert.False(Settings.Current.GoogleDriveAutoBackupEnabled);
        }

        [Fact]
        public void Settings_RoundTripAndAllNewParityOptions_Persist()
        {
            string dir = Path.Combine(_tempRoot, "SettingsTest");
            Settings.Load(dir);

            Assert.True(File.Exists(Settings.SettingsPath));
            Assert.True(Settings.Current.SessionHotkeysEnabled);
            Assert.True(Settings.Current.InstallDotNetRuntimes);
            Assert.True(Settings.Current.EnableNvapiMaxPerf);

            Settings.Current.RunStartupBatch = true;
            Settings.Current.Steam64Enabled = true;
            Settings.Current.SteamInputEnabled = true;
            Settings.Current.SessionHotkeysEnabled = false;
            Settings.Current.JumpIntoActionEnabled = true;
            Settings.Current.JumpIntoActionTarget = "730";
            Settings.Current.BingWallpaper = true;
            Settings.Current.CustomWallpaperPath = @"I:\Wallpapers\custom.png";
            Settings.Current.RegistryBackupIntervalSeconds = 10;
            Settings.Save();

            Settings.Load(dir);
            Assert.True(Settings.Current.RunStartupBatch);
            Assert.True(Settings.Current.Steam64Enabled);
            Assert.True(Settings.Current.SteamInputEnabled);
            Assert.False(Settings.Current.SessionHotkeysEnabled);
            Assert.True(Settings.Current.JumpIntoActionEnabled);
            Assert.Equal("730", Settings.Current.JumpIntoActionTarget);
            Assert.True(Settings.Current.BingWallpaper);
            Assert.Equal(@"I:\Wallpapers\custom.png", Settings.Current.CustomWallpaperPath);
            Assert.Equal(10, Settings.Current.RegistryBackupIntervalSeconds);

            File.WriteAllText(Settings.SettingsPath, "{broken_json!");
            Settings.Load(dir);
            Assert.False(Settings.Current.Steam64Enabled);
        }

        [Fact]
        public void ShortcutSync_BakLifecycle_SyncsArchivesAndRestoresAcrossSessions()
        {
            Assert.Equal("Waterfox.lnk.bak", ShortcutSync.ToBakFileName("Waterfox.lnk"));
            Assert.Equal("Docs.url.bak", ShortcutSync.ToBakFileName("Docs.url"));
            Assert.Null(ShortcutSync.ToBakFileName("notes.txt"));
            Assert.Equal("Waterfox.lnk", ShortcutSync.FromBakFileName("Waterfox.lnk.bak"));
            Assert.Null(ShortcutSync.FromBakFileName("notes.txt.bak"));

            string baseDir = Path.Combine(_tempRoot, "Persist");
            string desktopSession1 = Path.Combine(_tempRoot, "DesktopSession1");
            Directory.CreateDirectory(desktopSession1);

            File.WriteAllText(Path.Combine(desktopSession1, "Explorer++.lnk"), "fake-lnk-bytes-v1");
            File.WriteAllText(Path.Combine(desktopSession1, "GitHub.url"), "[InternetShortcut]\nURL=https://github.com");

            using (var sync1 = new ShortcutSync(baseDir, desktopSession1))
            {
                File.WriteAllText(Path.Combine(sync1.StoreDirectory, "Legacy.lnk"), "legacy-bytes");
                sync1.MigrateLegacyRawShortcuts();
                Assert.True(File.Exists(Path.Combine(sync1.StoreDirectory, "Legacy.lnk.bak")));

                sync1.RestoreSavedShortcuts();
                Assert.True(File.Exists(Path.Combine(desktopSession1, "Legacy.lnk")));

                sync1.SyncDesktopNow();
                Assert.True(File.Exists(Path.Combine(sync1.StoreDirectory, "Explorer++.lnk.bak")));
                Assert.True(File.Exists(Path.Combine(sync1.StoreDirectory, "GitHub.url.bak")));

                File.Delete(Path.Combine(desktopSession1, "Explorer++.lnk"));
                sync1.SyncDesktopNow();

                Assert.False(File.Exists(Path.Combine(sync1.StoreDirectory, "Explorer++.lnk.bak")));
                Assert.Contains(
                    Directory.GetFiles(sync1.BackupDirectory, "*.bak"),
                    f => f.EndsWith("Explorer++.lnk.bak", StringComparison.OrdinalIgnoreCase));
            }

            string desktopSession2 = Path.Combine(_tempRoot, "DesktopSession2");
            using (var sync2 = new ShortcutSync(baseDir, desktopSession2))
            {
                sync2.RestoreSavedShortcuts();
                Assert.True(File.Exists(Path.Combine(desktopSession2, "GitHub.url")));
                Assert.True(File.Exists(Path.Combine(desktopSession2, "Legacy.lnk")));
                Assert.False(File.Exists(Path.Combine(desktopSession2, "Explorer++.lnk")));
            }
        }

        [Fact]
        public async Task AppInstaller_DownloadsExtractsHandsOffSalsaSteamAndUpdates()
        {
            byte[] zipPayloadV1 = CreateZipWithFile("ToolA.exe", "binary-v1");
            byte[] zipPayloadV2 = CreateZipWithFile("nested/ToolA.exe", "binary-v2");
            byte[] exePayload = Encoding.UTF8.GetBytes("standalone-exe-v1");

            var routes = new Dictionary<string, byte[]>
            {
                ["/toola.zip"] = zipPayloadV1,
                ["/toolb.exe"] = exePayload
            };

            using (var server = new MiniHttpServer(routes))
            {
                string manifestJson = $@"[
                  {{
                    ""name"": ""ToolA"",
                    ""fileExtension"": ""zip"",
                    ""exeName"": ""ToolA.exe"",
                    ""run"": ""false"",
                    ""url"": ""{server.BaseUrl}/toola.zip"",
                    ""version"": ""1.0.0""
                  }},
                  {{
                    ""name"": ""ToolB"",
                    ""fileExtension"": ""exe"",
                    ""exeName"": ""ToolB.exe"",
                    ""run"": ""false"",
                    ""url"": ""{server.BaseUrl}/toolb.exe"",
                    ""version"": ""1.0.0""
                  }},
                  {{
                    ""name"": ""SalsaSteam 64-bit"",
                    ""fileExtension"": ""exe"",
                    ""exeName"": ""SalsaSteamStartup.exe"",
                    ""run"": ""false"",
                    ""url"": ""{server.BaseUrl}/salsasteam.exe"",
                    ""version"": ""1.0.4""
                  }}
                ]";
                routes["/apps.json"] = Encoding.UTF8.GetBytes(manifestJson);

                string appsRoot = Path.Combine(_tempRoot, "PortableApps");
                AppEntry salsaEntry = await AppInstaller.InstallAllAsync(
                    appsRoot,
                    $"{server.BaseUrl}/apps.json",
                    customAppsJsonPath: null,
                    useBuiltInFallback: false);

                Assert.NotNull(salsaEntry);
                Assert.Equal("SalsaSteamStartup.exe", salsaEntry.ExeName);

                string toolAExe = Path.Combine(appsRoot, "ToolA", "ToolA.exe");
                string toolBExe = Path.Combine(appsRoot, "ToolB.exe");
                Assert.Equal("binary-v1", File.ReadAllText(toolAExe));
                Assert.Equal("standalone-exe-v1", File.ReadAllText(toolBExe));

                int hitsAfterFirstInstall = server.RequestCount;
                await AppInstaller.InstallAllAsync(appsRoot, $"{server.BaseUrl}/apps.json", null, useBuiltInFallback: false);
                Assert.Equal(hitsAfterFirstInstall + 1, server.RequestCount);

                routes["/toola.zip"] = zipPayloadV2;
                string customManifestPath = Path.Combine(_tempRoot, "custom.json");
                File.WriteAllText(customManifestPath, $@"[
                  {{
                    ""name"": ""ToolA"",
                    ""fileExtension"": ""zip"",
                    ""exeName"": ""ToolA.exe"",
                    ""run"": ""false"",
                    ""url"": ""{server.BaseUrl}/toola.zip"",
                    ""version"": ""2.0.0""
                  }}
                ]");

                await AppInstaller.InstallAllAsync(appsRoot, manifestUrl: null, customManifestPath, useBuiltInFallback: false);
                Assert.Equal("binary-v2", File.ReadAllText(Path.Combine(appsRoot, "ToolA", "nested", "ToolA.exe")));
            }
        }

        [Fact]
        public void HotkeyService_ClassifiesAllFourSalsaNowSessionShortcuts()
        {
            // Ctrl + F4 -> CloseActiveWindow
            Assert.Equal(SessionHotkeyAction.CloseActiveWindow,
                HotkeyService.ClassifyKeyDown(0x73, ctrlDown: true, altDown: false, shiftDown: false, winDown: false));

            // Ctrl + L -> ToggleDesktop
            Assert.Equal(SessionHotkeyAction.ToggleDesktop,
                HotkeyService.ClassifyKeyDown(0x4C, ctrlDown: true, altDown: false, shiftDown: false, winDown: false));

            // Ctrl + Tab -> SwitchWindow
            Assert.Equal(SessionHotkeyAction.SwitchWindow,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: true, altDown: false, shiftDown: false, winDown: false));

            // Ctrl + Win -> OpenStartMenu
            Assert.Equal(SessionHotkeyAction.OpenStartMenu,
                HotkeyService.ClassifyKeyDown(0x5B, ctrlDown: true, altDown: false, shiftDown: false, winDown: false));

            // Negative cases (Alt+F4, Ctrl+Shift+Tab, plain L)
            Assert.Equal(SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x73, ctrlDown: false, altDown: true, shiftDown: false, winDown: false));
            Assert.Equal(SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: true, altDown: false, shiftDown: true, winDown: false));
            Assert.Equal(SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x4C, ctrlDown: false, altDown: false, shiftDown: false, winDown: false));
        }

        [Fact]
        public void HotkeyService_ClassifiesAltTabAndAltShiftTab()
        {
            // Alt + Tab -> AltTabNext
            Assert.Equal(SessionHotkeyAction.AltTabNext,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: false, altDown: true, shiftDown: false, winDown: false));

            // Alt + Shift + Tab -> AltTabPrevious
            Assert.Equal(SessionHotkeyAction.AltTabPrevious,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: false, altDown: true, shiftDown: true, winDown: false));

            // Ctrl+Alt+Tab (AltGr) and Win+Alt+Tab must not trigger AltTab
            Assert.Equal(SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: true, altDown: true, shiftDown: false, winDown: false));
            Assert.Equal(SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x09, ctrlDown: false, altDown: true, shiftDown: false, winDown: true));

            // Alt & Ctrl key release helpers for unified Alt+Tab / Ctrl+Tab switcher
            Assert.True(HotkeyService.IsAltKey(0x12)); // VK_MENU
            Assert.True(HotkeyService.IsAltKey(0xA4)); // VK_LMENU
            Assert.True(HotkeyService.IsAltKey(0xA5)); // VK_RMENU
            Assert.False(HotkeyService.IsAltKey(0x09)); // VK_TAB

            Assert.True(HotkeyService.IsCtrlKey(0x11)); // VK_CONTROL
            Assert.True(HotkeyService.IsCtrlKey(0xA2)); // VK_LCONTROL
            Assert.True(HotkeyService.IsCtrlKey(0xA3)); // VK_RCONTROL
            Assert.False(HotkeyService.IsCtrlKey(0x12));

            Assert.True(HotkeyService.IsReleaseForActiveSwitcher(SwitcherModifier.Alt, 0xA4));
            Assert.False(HotkeyService.IsReleaseForActiveSwitcher(SwitcherModifier.Alt, 0xA2));
            Assert.True(HotkeyService.IsReleaseForActiveSwitcher(SwitcherModifier.Ctrl, 0xA2));
            Assert.False(HotkeyService.IsReleaseForActiveSwitcher(SwitcherModifier.Ctrl, 0xA4));
            Assert.False(HotkeyService.IsReleaseForActiveSwitcher(SwitcherModifier.None, 0xA4));
        }

        [Fact]
        public void HotkeyService_WindowSwitcherSelectionMath_CyclesAndWrapsCorrectly()
        {
            // Empty list
            Assert.Equal(-1, HotkeyService.ComputeInitialSwitcherIndex(0, 0, reverse: false));
            Assert.Equal(-1, HotkeyService.ComputeNextSwitcherIndex(0, 0, reverse: false));

            // Single window always selects index 0
            Assert.Equal(0, HotkeyService.ComputeInitialSwitcherIndex(1, 0, reverse: false));
            Assert.Equal(0, HotkeyService.ComputeInitialSwitcherIndex(1, -1, reverse: true));

            // Multiple windows with foreground at index 0 -> Alt+Tab selects index 1 (MRU previous)
            Assert.Equal(1, HotkeyService.ComputeInitialSwitcherIndex(3, 0, reverse: false));
            Assert.Equal(2, HotkeyService.ComputeInitialSwitcherIndex(3, 0, reverse: true));

            // Foreground not in list (e.g. desktop focused) -> Alt+Tab selects 0, Alt+Shift+Tab selects last
            Assert.Equal(0, HotkeyService.ComputeInitialSwitcherIndex(3, -1, reverse: false));
            Assert.Equal(2, HotkeyService.ComputeInitialSwitcherIndex(3, -1, reverse: true));

            // Subsequent cycling forward & backward with wrap-around
            Assert.Equal(2, HotkeyService.ComputeNextSwitcherIndex(1, 3, reverse: false));
            Assert.Equal(0, HotkeyService.ComputeNextSwitcherIndex(2, 3, reverse: false));
            Assert.Equal(2, HotkeyService.ComputeNextSwitcherIndex(0, 3, reverse: true));
            Assert.Equal(1, HotkeyService.ComputeNextSwitcherIndex(2, 3, reverse: true));
        }

        [Fact]
        public void HotkeyService_ShouldIncludeWindow_FiltersShellToolCloakedAndZeroSizeWindows()
        {
            // Normal visible top-level app window
            Assert.True(HotkeyService.ShouldIncludeWindow("Chrome_WidgetWin_1", "Waterfox", true, false, false, 0, 1280, 720));

            // Minimized window is still switchable even if reported rect is 0x0
            Assert.True(HotkeyService.ShouldIncludeWindow("Notepad++", "notes.txt - Notepad++", true, true, false, 0, 0, 0));

            // Invisible, cloaked, or empty title windows are excluded
            Assert.False(HotkeyService.ShouldIncludeWindow("Chrome_WidgetWin_1", "Hidden", false, false, false, 0, 800, 600));
            Assert.False(HotkeyService.ShouldIncludeWindow("ApplicationFrameWindow", "Settings", true, false, true, 0, 800, 600));
            Assert.False(HotkeyService.ShouldIncludeWindow("Chrome_WidgetWin_1", "   ", true, false, false, 0, 800, 600));

            // Tool windows and WS_EX_NOACTIVATE (without WS_EX_APPWINDOW) are excluded
            Assert.False(HotkeyService.ShouldIncludeWindow("ToolPalette", "Tools", true, false, false, NativeMethods.WS_EX_TOOLWINDOW, 300, 400));
            Assert.False(HotkeyService.ShouldIncludeWindow("Overlay", "HUD", true, false, false, NativeMethods.WS_EX_NOACTIVATE, 300, 400));
            Assert.True(HotkeyService.ShouldIncludeWindow("AppWin", "App", true, false, false, NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_APPWINDOW, 300, 400));

            // Zero-size non-minimized helper window is excluded
            Assert.False(HotkeyService.ShouldIncludeWindow("HelperWnd", "Helper", true, false, false, 0, 0, 0));

            // Owned dialog of a visible titled app window is excluded unless WS_EX_APPWINDOW is set
            Assert.False(HotkeyService.ShouldIncludeWindow("#32770", "Find & Replace", true, false, false, 0, 400, 200, hasVisibleTitledOwner: true));
            Assert.True(HotkeyService.ShouldIncludeWindow("AppChild", "Detached Window", true, false, false, NativeMethods.WS_EX_APPWINDOW, 400, 200, hasVisibleTitledOwner: true));

            // Desktop shell & GFN system windows are excluded
            Assert.False(HotkeyService.ShouldIncludeWindow("Progman", "Program Manager", true, false, false, 0, 1920, 1080));
            Assert.False(HotkeyService.ShouldIncludeWindow("WorkerW", "Desktop", true, false, false, 0, 1920, 1080));
            Assert.False(HotkeyService.ShouldIncludeWindow("Shell_TrayWnd", "Taskbar", true, false, false, 0, 1920, 40));
            Assert.False(HotkeyService.ShouldIncludeWindow("NvContainerWindowClass", "NVIDIA", true, false, false, 0, 100, 100));
            Assert.False(HotkeyService.ShouldIncludeWindow("ZxClass", "StartHookWindow", true, false, false, 0, 200, 200));
            Assert.False(HotkeyService.ShouldIncludeWindow("ZxClass", "CustomExplorer", true, false, false, 0, 200, 200));
        }

        [Fact]
        public void NvidiaManager_AllocDwordSetting_WritesExactNvdrsMemoryLayout()
        {
            IntPtr ptr = NvidiaManager.AllocDwordSetting(
                NvidiaManager.SETTING_ID_POWER_MANAGEMENT_MODE,
                NvidiaManager.POWER_MANAGEMENT_PREFER_MAX);
            try
            {
                Assert.NotEqual(IntPtr.Zero, ptr);
                Assert.Equal(unchecked((int)NvidiaManager.NVDRS_SETTING_VER), Marshal.ReadInt32(ptr, 0));
                Assert.Equal(unchecked((int)NvidiaManager.SETTING_ID_POWER_MANAGEMENT_MODE), Marshal.ReadInt32(ptr, NvidiaManager.OFFSET_SETTING_ID));
                Assert.Equal(0, Marshal.ReadInt32(ptr, NvidiaManager.OFFSET_SETTING_TYPE));
                Assert.Equal(1, Marshal.ReadInt32(ptr, NvidiaManager.OFFSET_CURRENT_VALUE));
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        [Fact]
        public void SessionGuard_BrickPrevention_RemovesVdfWithLaunchOptions()
        {
            string cleanVdf = Path.Combine(_tempRoot, "clean_localconfig.vdf");
            File.WriteAllText(cleanVdf, "\"UserLocalConfigStore\"\n{\n  \"Software\" { }\n}");
            Assert.False(SessionGuard.InspectAndCleanVdfFile(cleanVdf));
            Assert.True(File.Exists(cleanVdf));

            string brickVdf = Path.Combine(_tempRoot, "brick_localconfig.vdf");
            File.WriteAllText(brickVdf, "\"apps\"\n{\n  \"730\" { \"LaunchOptions\" \"-console -novid\" }\n}");
            Assert.True(SessionGuard.InspectAndCleanVdfFile(brickVdf));
            Assert.False(File.Exists(brickVdf));
        }

        [Fact]
        public void GameSavesManager_PersistsExistingFilesAndCleansDxCache()
        {
            string savesRoot = Path.Combine(_tempRoot, "Game Saves");
            string dxCache = Path.Combine(savesRoot, "DXCache");
            Directory.CreateDirectory(dxCache);
            File.WriteAllText(Path.Combine(dxCache, "shader.bin"), "bloat");

            GameSavesManager.RemoveDxCacheBloat(savesRoot);
            Assert.False(Directory.Exists(dxCache));

            string srcGames = Path.Combine(_tempRoot, "steam_games");
            Directory.CreateDirectory(Path.Combine(srcGames, "icons"));
            File.WriteAllText(Path.Combine(srcGames, "icons", "app.ico"), "icon-bytes");

            string persistedGames = Path.Combine(savesRoot, "games");
            GameSavesManager.PersistExistingContentsIfNotJunction(srcGames, persistedGames);
            Assert.Equal("icon-bytes", File.ReadAllText(Path.Combine(persistedGames, "icons", "app.ico")));
        }

        [Fact]
        public void SalsaSteamManager_ValidatesMzPeHeaderAndMinimumSize()
        {
            string tinyFile = Path.Combine(_tempRoot, "tiny.exe");
            File.WriteAllBytes(tinyFile, new byte[] { (byte)'M', (byte)'Z', 0, 0 });
            Assert.False(SalsaSteamManager.IsValidPeExecutable(tinyFile));

            string badMagic = Path.Combine(_tempRoot, "bad.exe");
            File.WriteAllBytes(badMagic, new byte[20 * 1024]);
            Assert.False(SalsaSteamManager.IsValidPeExecutable(badMagic));

            string validPe = Path.Combine(_tempRoot, "valid.exe");
            byte[] peBytes = new byte[20 * 1024];
            peBytes[0] = (byte)'M';
            peBytes[1] = (byte)'Z';
            File.WriteAllBytes(validPe, peBytes);
            Assert.True(SalsaSteamManager.IsValidPeExecutable(validPe));
        }

        [Fact]
        public void DotNetInstaller_SafeExtractBlocksZipSlipAndDetectsFrameworks()
        {
            string zipPath = Path.Combine(_tempRoot, "runtime.zip");
            using (FileStream fs = File.Create(zipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry safe = archive.CreateEntry("shared/Microsoft.NETCore.App/8.0.11/core.dll");
                using (var w = new StreamWriter(safe.Open())) w.Write("ok");

                ZipArchiveEntry win = archive.CreateEntry("shared/Microsoft.WindowsDesktop.App/8.0.11/win.dll");
                using (var w = new StreamWriter(win.Open())) w.Write("ok");

                ZipArchiveEntry asp = archive.CreateEntry("shared/Microsoft.AspNetCore.App/8.0.11/asp.dll");
                using (var w = new StreamWriter(asp.Open())) w.Write("ok");

                ZipArchiveEntry traversal = archive.CreateEntry("../../escaped.dll");
                using (var w = new StreamWriter(traversal.Open())) w.Write("evil");
            }

            Assert.True(DotNetInstaller.IsIntactZip(zipPath));

            string extractDir = Path.Combine(_tempRoot, "dotnet_extract");
            Directory.CreateDirectory(extractDir);
            DotNetInstaller.SafeExtractZip(zipPath, extractDir);

            Assert.False(File.Exists(Path.Combine(_tempRoot, "escaped.dll")));
            Assert.True(DotNetInstaller.IsChannelInstalled("8.0", extractDir));
            Assert.False(DotNetInstaller.IsChannelInstalled("9.0", extractDir));
        }

        [Fact]
        public void SilentAppInstaller_AddPathIfMissing_DeduplicatesIgnoringTrailingSlashes()
        {
            string p = SilentAppInstaller.AddPathIfMissing(@"C:\Windows\System32;I:\Apps\Powershell\", @"I:\Apps\Powershell");
            Assert.Equal(@"C:\Windows\System32;I:\Apps\Powershell\", p);

            string p2 = SilentAppInstaller.AddPathIfMissing(p, @"C:\Users\Kiosk\AppData\Local\Microsoft\dotnet");
            Assert.Contains(@"Microsoft\dotnet", p2);
        }

        [Fact]
        public void JumpIntoAction_NormalizesAppIdsAndDetectsSteamUrls()
        {
            Assert.Equal("steam://run/730", JumpIntoAction.NormalizeTarget("  730 "));
            Assert.Equal("steam://run/570", JumpIntoAction.NormalizeTarget("steam://run/570"));
            Assert.True(JumpIntoAction.IsSteamProtocolTarget("steam://run/730"));

            string urlFile = Path.Combine(_tempRoot, "CS2.url");
            File.WriteAllText(urlFile, "[InternetShortcut]\r\nURL=steam://rungameid/730\r\n");
            Assert.True(JumpIntoAction.IsSteamProtocolTarget(urlFile));
        }

        [Fact]
        public void StartupRunner_EnsuresDefaultBatchWithoutOverwritingUserEdits()
        {
            string dir = Path.Combine(_tempRoot, "BatchTest");
            Directory.CreateDirectory(dir);

            StartupRunner.EnsureBatchExists(dir);
            string batchPath = StartupRunner.GetBatchPath(dir);
            Assert.True(File.Exists(batchPath));
            Assert.Contains("@echo off", File.ReadAllText(batchPath));

            File.WriteAllText(batchPath, "@echo off\r\nstart https://example.com\r\n");
            StartupRunner.EnsureBatchExists(dir);
            Assert.Contains("https://example.com", File.ReadAllText(batchPath));
        }

        [Fact]
        public void ArgQuoter_EscapesSpacesQuotesAndTrailingBackslashes()
        {
            Assert.Equal("--settings", ArgQuoter.QuoteSingle("--settings"));
            Assert.Equal("\"\"", ArgQuoter.QuoteSingle(""));
            Assert.Equal("\"I:\\My Apps\\apps.json\"", ArgQuoter.QuoteSingle(@"I:\My Apps\apps.json"));
            Assert.Equal("\"C:\\My Dir\\\\\"", ArgQuoter.QuoteSingle(@"C:\My Dir\"));
            Assert.Equal(
                "--apps-json \"I:\\My Files\\custom apps.json\"",
                ArgQuoter.JoinArguments(new[] { "--apps-json", @"I:\My Files\custom apps.json" }));
        }

        [Fact]
        public void AllFiveManifests_MatchFullSalsaNowParity()
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

            // 1. All 15 desktop apps (including portable Antigravity CLI, qBittorrent, WinRust, and SalsaSteam, zero dead salsanowfiles.work URLs)
            string appsPath = Path.Combine(repoRoot, "manifests", "apps.json");
            using (FileStream fs = File.OpenRead(appsPath))
            {
                var apps = (List<AppEntry>)new DataContractJsonSerializer(typeof(List<AppEntry>)).ReadObject(fs);
                Assert.Equal(15, apps.Count);
                Assert.Equal(15, DefaultManifests.GetDefaultDesktopApps().Count);
                Assert.Contains(apps, a => a.Name == "Waterfox");
                Assert.Contains(apps, a => a.Name == "7-Zip");
                Assert.Contains(apps, a => a.Name == "PeaZip File Explorer Archiver" && a.ExeName == "peazip.exe");
                Assert.Contains(apps, a => a.Name == "NVIDIA Profile Inspector");
                Assert.Contains(apps, a => a.Name == "FDM");
                Assert.Contains(apps, a => a.Name == "Heroic Launcher");
                Assert.Contains(apps, a => a.Name == "Antigravity CLI" && a.ExeName == "agy.exe");
                Assert.Contains(apps, a => a.Name == "qBittorrent" && a.ExeName == "qbittorrent.exe");
                Assert.Contains(apps, a => a.Name == "WinRust" && a.FileExtension == "winrust" && a.ExeName == "rust-explorer.exe");
                Assert.Contains(apps, a => a.Name == "SalsaSteam" && a.ExeName == "SteamSetup.exe");
                Assert.All(apps, a => Assert.DoesNotContain("salsanowfiles.work", a.Url, StringComparison.OrdinalIgnoreCase));
                Assert.All(DefaultManifests.GetDefaultDesktopApps(), a => Assert.DoesNotContain("salsanowfiles.work", a.Url, StringComparison.OrdinalIgnoreCase));
            }

            // 2. Silent apps (Powershell 7 + Aria2)
            string silentPath = Path.Combine(repoRoot, "manifests", "silent-apps.json");
            using (FileStream fs = File.OpenRead(silentPath))
            {
                var silent = (List<SilentAppEntry>)new DataContractJsonSerializer(typeof(List<SilentAppEntry>)).ReadObject(fs);
                Assert.Equal(2, silent.Count);
                Assert.Equal(2, DefaultManifests.GetDefaultSilentApps().Count);
                Assert.Contains(silent, s => s.Name == "Powershell" && s.FileName == "pwsh");
                Assert.Contains(silent, s => s.Name == "Aria2" && s.FileName == "aria2c" && s.Archive == "true");
                Assert.All(silent, s => Assert.DoesNotContain("salsanowfiles.work", s.Url, StringComparison.OrdinalIgnoreCase));
            }

            // 3. Desktop shell (WinXShell / WinXShell.exe)
            string desktopPath = Path.Combine(repoRoot, "manifests", "desktop.json");
            using (FileStream fs = File.OpenRead(desktopPath))
            {
                var shells = (List<DesktopShellEntry>)new DataContractJsonSerializer(typeof(List<DesktopShellEntry>)).ReadObject(fs);
                Assert.Single(shells);
                Assert.Equal("WinXShell", shells[0].Name);
                Assert.Equal("WinXShell.exe", shells[0].ExeName);
                Assert.DoesNotContain("salsanowfiles.work", shells[0].Url, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("WinXShell.exe", DefaultManifests.GetDefaultDesktopShells()[0].ExeName);
            }

            // 4. Game saves paths
            string savesPath = Path.Combine(repoRoot, "manifests", "gamesaves.json");
            using (FileStream fs = File.OpenRead(savesPath))
            {
                var saves = (GameSavesConfig)new DataContractJsonSerializer(typeof(GameSavesConfig)).ReadObject(fs);
                Assert.Equal(2, saves.Paths.Count);
            }

            // 5. All 6 registry hives + 5s interval
            string regPath = Path.Combine(repoRoot, "manifests", "registry.json");
            using (FileStream fs = File.OpenRead(regPath))
            {
                var reg = (RegistryBackupConfig)new DataContractJsonSerializer(typeof(RegistryBackupConfig)).ReadObject(fs);
                Assert.Equal(5, reg.BackupIntervalSeconds);
                Assert.Equal(6, reg.RegistryKeys.Count);
            }
        }

        [Fact]
        public void OpenShellConfig_BuildsValidXml_WithWorkingShutdownAndNoLegacyBranding()
        {
            string xml = SilentAppInstaller.BuildOpenShellMenuSettingsXml(
                @"I:\Apps\GFNUnchained",
                @"I:\Apps\GFNUnchained\SilentApps\Open-Shell",
                @"I:\Apps\GFNUnchained\GFNUnchained.exe");

            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(xml);

            Assert.Contains("<ShutdownCommand value=\"CommandNone\"/>", xml);
            Assert.Contains("--shutdown", xml);
            Assert.Contains("--settings", xml);
            Assert.Contains("Shutdown Session", xml);
            Assert.Contains("GFN Unchained Hub", xml);
            Assert.DoesNotContain("SalsaNOW", xml, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void OpenShellConfig_ShouldApply_DetectsBrokenDefaultAndLegacySettings()
        {
            Assert.True(SilentAppInstaller.ShouldApplyOpenShellConfig(null, null));
            Assert.True(SilentAppInstaller.ShouldApplyOpenShellConfig("CommandShutdown", new[] { "Item23.Command=\"I:\\Apps\\GFNUnchained\\GFNUnchained.exe\" --shutdown" }));
            Assert.True(SilentAppInstaller.ShouldApplyOpenShellConfig("CommandNone", new[] { "Item16.Label=SalsaNOW Settings", "Item23.Command=\"x\" --shutdown" }));
            Assert.True(SilentAppInstaller.ShouldApplyOpenShellConfig("CommandNone", new[] { "Item23.Command=taskkill /f /im steam.exe" }));
            Assert.False(SilentAppInstaller.ShouldApplyOpenShellConfig("CommandNone", new[]
            {
                "Item16.Command=\"I:\\Apps\\GFNUnchained\\GFNUnchained.exe\" --settings",
                "Item23.Command=\"I:\\Apps\\GFNUnchained\\GFNUnchained.exe\" --shutdown"
            }));
        }

        [Fact]
        public void BootProfiler_ReportsSlowestStageSlowestItemAndGbStorage()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "gfn_prof_" + Guid.NewGuid().ToString("N"));
            try
            {
                string portableDir = Path.Combine(tempDir, "PortableApps");
                Directory.CreateDirectory(portableDir);
                File.WriteAllBytes(Path.Combine(portableDir, "dummy.bin"), new byte[2 * 1024 * 1024]); // 2 MB

                BootProfiler.Reset();
                BootProfiler.RecordStage("Desktop Shortcut Sync", TimeSpan.FromMilliseconds(180));
                BootProfiler.RecordStage("Desktop Apps (PortableApps)", TimeSpan.FromSeconds(8.42));
                BootProfiler.RecordItem("App: Explorer++", TimeSpan.FromMilliseconds(450), 0, "cached");
                BootProfiler.RecordItem("App: Waterfox", TimeSpan.FromSeconds(6.15), 120L * 1024 * 1024, "downloaded+extracted");

                Assert.Equal("Desktop Apps (PortableApps)", BootProfiler.GetSlowestStage().Name);
                Assert.Equal("App: Waterfox", BootProfiler.GetSlowestItem().Name);
                Assert.Equal(120L * 1024 * 1024, BootProfiler.GetTotalDownloadedBytes());

                List<string> lines = BootProfiler.BuildSummaryLines(tempDir, TimeSpan.FromSeconds(10.25));
                string joined = string.Join("\n", lines);

                Assert.Contains("Total Boot Time : 10.25 s", joined);
                Assert.Contains("Slowest Stage   : Desktop Apps (PortableApps) (8.42 s)", joined);
                Assert.Contains("Slowest Item    : App: Waterfox (6.15 s", joined);
                Assert.Contains("GB", joined);
                Assert.Contains("PortableApps", joined);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void SteamDetach_DetachedEnvBlock_StripsSteamTrackingAndPreservesShaderCache()
        {
            var source = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SystemRoot"] = @"C:\Windows",
                ["SteamAppId"] = "123456",
                ["SteamGameId"] = "123456",
                ["SteamOverlayGameId"] = "123456",
                ["VALVE_TEST"] = "1",
                ["__GL_SHADER_DISK_CACHE_PATH"] = @"C:\NvCache",
                ["DXVK_STATE_CACHE_PATH"] = @"C:\DxvkCache",
                ["PATH"] = @"C:\Windows\System32;C:\Program Files (x86)\Steam;I:\Tools"
            };

            string block = SteamDetach.BuildDetachedEnvironmentBlock(source, preserveShaderCache: true);
            Assert.EndsWith("\0\0", block);

            string[] entries = block.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("__GL_SHADER_DISK_CACHE_PATH=C:\\NvCache", entries);
            Assert.Contains("DXVK_STATE_CACHE_PATH=C:\\DxvkCache", entries);
            Assert.Contains("PATH=C:\\Windows\\System32;I:\\Tools", entries);
            Assert.Contains("SystemRoot=C:\\Windows", entries);
            Assert.DoesNotContain(entries, e => e.StartsWith("SteamAppId=", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.StartsWith("SteamGameId=", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.StartsWith("VALVE_TEST=", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SteamDetach_DetachedCommandLine_PreservesUserArgsAndStripsPriorDetachFlags()
        {
            string cmd = SteamDetach.BuildDetachedCommandLine(
                @"I:\Apps\GFN Unchained\GFNUnchained.exe",
                "--detached",
                new[] { "--detach-trampoline", "--apps-json", @"I:\My Apps\custom.json" });

            Assert.Equal("\"I:\\Apps\\GFN Unchained\\GFNUnchained.exe\" --detached --apps-json \"I:\\My Apps\\custom.json\"", cmd);
        }

        [Fact]
        public async Task GoogleDriveAuth_PersistsPlainJsonRefreshTokenAndRefreshesSilently()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "gfn_gdauth_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                string verifier = GoogleDriveAuth.CreateCodeVerifier();
                string challenge = GoogleDriveAuth.CreateCodeChallenge(verifier);
                string authUrl = GoogleDriveAuth.BuildAuthorizationUrl("my-client-id", "http://127.0.0.1:54321/callback/", challenge, "state123");

                Assert.Contains("scope=https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fdrive.file", authUrl);
                Assert.Contains("access_type=offline", authUrl);
                Assert.Contains("code_challenge_method=S256", authUrl);

                GoogleDriveAuth.SaveStore(tempDir, new GoogleDriveTokenStore
                {
                    ClientId = "my-client-id",
                    ClientSecret = "my-secret",
                    RefreshToken = "refresh-xyz",
                    AccessToken = "expired-token",
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10).ToString("O"),
                    AccountEmail = "gamer@example.com"
                });

                // Must be stored as plain JSON without DPAPI so future GFN VMs can read it.
                string rawJson = File.ReadAllText(GoogleDriveAuth.GetAuthFilePath(tempDir));
                Assert.Contains("refresh-xyz", rawJson);
                Assert.True(GoogleDriveAuth.IsConnected(tempDir));

                var handler = new FakeGoogleDriveHandler();
                using (var http = new HttpClient(handler))
                {
                    string freshToken = await GoogleDriveAuth.GetValidAccessTokenAsync(
                        tempDir,
                        CancellationToken.None,
                        "https://mock.local/token",
                        http);

                    Assert.Equal("fresh-access-token-1", freshToken);
                    Assert.Equal(1, handler.TokenRefreshCount);

                    // Second call uses cached fresh access token without hitting token endpoint again.
                    string cachedToken = await GoogleDriveAuth.GetValidAccessTokenAsync(
                        tempDir,
                        CancellationToken.None,
                        "https://mock.local/token",
                        http);
                    Assert.Equal("fresh-access-token-1", cachedToken);
                    Assert.Equal(1, handler.TokenRefreshCount);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task GoogleDriveBackup_ExcludesPortableApps_VersionsSnapshots_AndRestoresMissingOrNewer()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "gfn_gdbackup_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                Directory.CreateDirectory(Path.Combine(tempDir, "PortableApps", "Waterfox"));
                Directory.CreateDirectory(Path.Combine(tempDir, "Registry"));
                Directory.CreateDirectory(Path.Combine(tempDir, "RegistryBackups"));
                Directory.CreateDirectory(Path.Combine(tempDir, "DesktopShortcuts"));
                Directory.CreateDirectory(Path.Combine(tempDir, "Game Saves", "Cyberpunk2077"));
                Directory.CreateDirectory(Path.Combine(tempDir, "Game Saves", "DXCache"));

                File.WriteAllText(Path.Combine(tempDir, "settings.json"), "{\"googleDriveAutoBackupEnabled\":true}");
                File.WriteAllText(Path.Combine(tempDir, "custom-apps.json"), "[]");
                File.WriteAllText(Path.Combine(tempDir, "StartupBatch.bat"), "echo hi");
                File.WriteAllText(Path.Combine(tempDir, "Registry", "Custom.reg"), "REGEDIT4");
                File.WriteAllText(Path.Combine(tempDir, "RegistryBackups", "Software.reg"), "REGEDIT4");
                File.WriteAllText(Path.Combine(tempDir, "DesktopShortcuts", "Hub.lnk.bak"), "shortcut");
                File.WriteAllText(Path.Combine(tempDir, "PortableApps", "Waterfox", "waterfox.exe"), "HUGE_BINARY");
                File.WriteAllText(Path.Combine(tempDir, "Game Saves", "Cyberpunk2077", "save01.dat"), "v1-save");
                File.WriteAllText(Path.Combine(tempDir, "Game Saves", "DXCache", "shader.bin"), "cache-bloat");

                // Verify allowlist skips PortableApps and DXCache
                List<BackupFileSpec> profileFiles = GoogleDriveBackupService.CollectProfileFiles(tempDir);
                Assert.Contains(profileFiles, f => f.ArchiveRelativePath.Equals("settings.json", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(profileFiles, f => f.ArchiveRelativePath.EndsWith("Software.reg", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(profileFiles, f => f.ArchiveRelativePath.EndsWith("Hub.lnk.bak", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(profileFiles, f => f.ArchiveRelativePath.IndexOf("PortableApps", StringComparison.OrdinalIgnoreCase) >= 0);

                Dictionary<string, List<BackupFileSpec>> gameTargets = GoogleDriveBackupService.CollectGameSaveTargets(tempDir);
                Assert.True(gameTargets.ContainsKey("Cyberpunk2077"));
                Assert.False(gameTargets.ContainsKey("DXCache"));

                // Persist mock auth store
                GoogleDriveAuth.SaveStore(tempDir, new GoogleDriveTokenStore
                {
                    ClientId = "cid",
                    RefreshToken = "rt",
                    AccessToken = "valid-token",
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1).ToString("O")
                });

                var handler = new FakeGoogleDriveHandler();
                using (var http = new HttpClient(handler))
                {
                    var driveClient = new GoogleDriveClient(http, "https://mock.local/drive/v3", "https://mock.local/upload/drive/v3");

                    // 1. Initial backup uploads both Profile and Cyberpunk2077
                    BackupRunResult run1 = await GoogleDriveBackupService.BackupAsync(
                        tempDir, force: false, CancellationToken.None, snapshotsToKeepOverride: 3, driveClient: driveClient);
                    Assert.Equal(2, run1.UploadedTargets);
                    Assert.Equal(0, run1.SkippedTargets);

                    // 2. Second backup with no file changes skips both targets
                    BackupRunResult run2 = await GoogleDriveBackupService.BackupAsync(
                        tempDir, force: false, CancellationToken.None, snapshotsToKeepOverride: 3, driveClient: driveClient);
                    Assert.Equal(0, run2.UploadedTargets);
                    Assert.Equal(2, run2.SkippedTargets);

                    // 3. Modify Cyberpunk2077 save 3 times to test incremental upload, PATCH latest.zip, and rolling pruning (keep 3)
                    string savePath = Path.Combine(tempDir, "Game Saves", "Cyberpunk2077", "save01.dat");
                    for (int i = 2; i <= 4; i++)
                    {
                        File.WriteAllText(savePath, $"v{i}-save-data-{new string('x', i)}");
                        File.SetLastWriteTimeUtc(savePath, DateTime.UtcNow.AddSeconds(i * 10));
                        BackupRunResult r = await GoogleDriveBackupService.BackupAsync(
                            tempDir, force: false, CancellationToken.None, snapshotsToKeepOverride: 3, driveClient: driveClient);
                        Assert.Equal(1, r.UploadedTargets);
                        Assert.Equal(1, r.SkippedTargets);
                    }

                    Assert.True(handler.PatchCount >= 3);
                    Assert.True(handler.DeleteCount >= 1);

                    // 4. Delete save locally & make StartupBatch newer locally, then run boot restore (onlyIfMissingOrOlder: true)
                    File.Delete(savePath);
                    string batchPath = Path.Combine(tempDir, "StartupBatch.bat");
                    File.WriteAllText(batchPath, "echo newer-local");
                    File.SetLastWriteTimeUtc(batchPath, DateTime.UtcNow.AddHours(2));

                    RestoreRunResult restore = await GoogleDriveBackupService.RestoreAsync(
                        tempDir, onlyIfMissingOrOlder: true, CancellationToken.None, driveClient: driveClient);

                    Assert.True(File.Exists(savePath));
                    Assert.Equal("v4-save-data-xxxx", File.ReadAllText(savePath));
                    Assert.Equal("echo newer-local", File.ReadAllText(batchPath));
                    Assert.True(restore.RestoredFiles >= 1);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void GeminiPersistence_MigratesExistingGeminiData_InjectsApiKey_AndResolvesPortableCli()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_Gemini");
            string fakeProfile = Path.Combine(_tempRoot, "FakeUserProfile");
            string localGemini = Path.Combine(fakeProfile, ".gemini");
            Directory.CreateDirectory(Path.Combine(localGemini, "antigravity", "brain", "conv-1"));
            File.WriteAllText(
                Path.Combine(localGemini, "antigravity", "brain", "conv-1", "notes.md"),
                "# Persistent brain artifact");

            Assert.Equal(Path.Combine(baseDir, "Gemini"), GeminiPersistenceManager.GetPersistedGeminiDir(baseDir));
            Assert.Equal(localGemini, GeminiPersistenceManager.GetGeminiLinkPath(fakeProfile));

            bool ok = GeminiPersistenceManager.SetupGeminiJunction(baseDir, fakeProfile);
            Assert.True(ok);
            Assert.Equal(
                "# Persistent brain artifact",
                File.ReadAllText(Path.Combine(baseDir, "Gemini", "antigravity", "brain", "conv-1", "notes.md")));

            // Portable CLI lookup
            string portableApps = Path.Combine(baseDir, "PortableApps");
            Directory.CreateDirectory(portableApps);
            string agyExe = Path.Combine(portableApps, "agy.exe");
            File.WriteAllText(agyExe, "fake-agy-binary");
            Assert.Equal(agyExe, GeminiPersistenceManager.FindAntigravityCliExe(baseDir));

            // Settings persistence + process env injection for GEMINI_API_KEY
            string prevKey = Environment.GetEnvironmentVariable(GeminiPersistenceManager.GeminiApiKeyEnvVar);
            try
            {
                Settings.Load(baseDir);
                Assert.Equal(string.Empty, Settings.Current.GeminiApiKey);

                Settings.Current.GeminiApiKey = "AIzaTestKey12345";
                Settings.Save();
                Settings.Load(baseDir);
                Assert.Equal("AIzaTestKey12345", Settings.Current.GeminiApiKey);

                GeminiPersistenceManager.ApplyGeminiApiKey("  AIzaTestKey12345  ", baseDir);
                Assert.Equal("AIzaTestKey12345", Environment.GetEnvironmentVariable(GeminiPersistenceManager.GeminiApiKeyEnvVar));
                string cliSettingsPath = Path.Combine(baseDir, "Gemini", "antigravity-cli", "settings.json");
                Assert.True(File.Exists(cliSettingsPath));
                Assert.Contains("\"modelProvider\": \"gemini\"", File.ReadAllText(cliSettingsPath));

                GeminiPersistenceManager.ApplyGeminiApiKey(string.Empty, baseDir);
                Assert.Null(Environment.GetEnvironmentVariable(GeminiPersistenceManager.GeminiApiKeyEnvVar));
            }
            finally
            {
                Environment.SetEnvironmentVariable(GeminiPersistenceManager.GeminiApiKeyEnvVar, prevKey);
            }
        }

        [Fact]
        public void GeminiPersistence_WindowsCredentialStore_FiltersMergesPersistsAndMatchesX64Layout()
        {
            // Verify Win32 x64 CREDENTIALW struct layout matches 80 bytes
            if (IntPtr.Size == 8)
                Assert.Equal(80, Marshal.SizeOf(typeof(GeminiPersistenceManager.NATIVE_CREDENTIAL)));

            // Filtering: persist Antigravity/Gemini/Google generic credentials, skip Windows system entries
            Assert.True(GeminiPersistenceManager.ShouldPersistCredential(GeminiPersistenceManager.CRED_TYPE_GENERIC, "gemini", "antigravity"));
            Assert.True(GeminiPersistenceManager.ShouldPersistCredential(GeminiPersistenceManager.CRED_TYPE_GENERIC, "antigravity-cli", "user@example.com"));
            Assert.False(GeminiPersistenceManager.ShouldPersistCredential(2, "gemini", "antigravity")); // non-generic type
            Assert.False(GeminiPersistenceManager.ShouldPersistCredential(GeminiPersistenceManager.CRED_TYPE_GENERIC, "WindowsLive:target=virtualapp/didlogical", "kiosk"));
            Assert.False(GeminiPersistenceManager.ShouldPersistCredential(GeminiPersistenceManager.CRED_TYPE_GENERIC, "MicrosoftAccount:user=test", "kiosk"));
            Assert.False(GeminiPersistenceManager.ShouldPersistCredential(GeminiPersistenceManager.CRED_TYPE_GENERIC, "Virtualapp/didlogical", "kiosk"));

            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_WinCred");
            string token1 = Convert.ToBase64String(Encoding.UTF8.GetBytes("oauth-refresh-token-v1"));
            string token2 = Convert.ToBase64String(Encoding.UTF8.GetBytes("oauth-refresh-token-v2"));
            string otherToken = Convert.ToBase64String(Encoding.UTF8.GetBytes("other-service-token"));

            var initial = new List<PersistedWindowsCredential>
            {
                new PersistedWindowsCredential { TargetName = "gemini", UserName = "antigravity", CredentialBlobBase64 = token1, Persist = 2 },
                new PersistedWindowsCredential { TargetName = "other-cli", UserName = "dev", CredentialBlobBase64 = otherToken, Persist = 2 }
            };
            var incoming = new List<PersistedWindowsCredential>
            {
                new PersistedWindowsCredential { TargetName = "GEMINI", UserName = "antigravity", CredentialBlobBase64 = token2, Persist = 2 }
            };

            List<PersistedWindowsCredential> merged = GeminiPersistenceManager.MergeCredentials(initial, incoming);
            Assert.Equal(2, merged.Count);
            Assert.Equal(token2, merged.Single(c => c.TargetName.Equals("gemini", StringComparison.OrdinalIgnoreCase)).CredentialBlobBase64);
            Assert.Equal(otherToken, merged.Single(c => c.TargetName == "other-cli").CredentialBlobBase64);

            GeminiPersistenceManager.SaveCredentialStore(baseDir, new PersistedCredentialStore { Credentials = merged });
            Assert.Equal(2, GeminiPersistenceManager.GetSavedCredentialCount(baseDir));

            PersistedCredentialStore reloaded = GeminiPersistenceManager.LoadCredentialStore(baseDir);
            Assert.Equal(2, reloaded.Credentials.Count);
            Assert.Equal(
                GeminiPersistenceManager.ComputeCredentialFingerprint(merged),
                GeminiPersistenceManager.ComputeCredentialFingerprint(reloaded.Credentials));
        }

        [Fact]
        public void SilentAppInstaller_FindsNestedWaterfox_UsesOsintCommand_AndClearsBrokenBrowserEnv()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_Browser");
            string nestedWaterfox = Path.Combine(baseDir, "PortableApps", "Waterfox", "App", "waterfox.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(nestedWaterfox));
            File.WriteAllText(nestedWaterfox, "fake-waterfox");

            string found = SilentAppInstaller.FindPortableBinary(Path.Combine(baseDir, "PortableApps", "Waterfox"), "waterfox.exe");
            Assert.Equal(nestedWaterfox, found);
            Assert.Equal($"\"{nestedWaterfox}\" -osint -url \"%1\"", SilentAppInstaller.BuildWaterfoxOpenCommand(nestedWaterfox));

            Assert.True(SilentAppInstaller.IsWaterfoxProgId("WaterfoxURL-6F940AC27A98DD61"));
            Assert.True(SilentAppInstaller.IsWaterfoxProgId(SilentAppInstaller.WaterfoxProgId));
            Assert.False(SilentAppInstaller.IsWaterfoxProgId("MSEdgeHTM"));

            string prevBrowser = Environment.GetEnvironmentVariable("BROWSER");
            try
            {
                Environment.SetEnvironmentVariable("BROWSER", nestedWaterfox);
                Assert.Equal(DefaultBrowserResult.AppliedSilently, SilentAppInstaller.SetWaterfoxAsDefaultBrowser(baseDir));
                Assert.Null(Environment.GetEnvironmentVariable("BROWSER"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("BROWSER", prevBrowser);
            }
        }

        [Fact]
        public void Settings_SchemaV4_SeedsDefaultExtraFolders_AndPreservesUserEmptyList()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_SchemaV4");
            Directory.CreateDirectory(baseDir);

            // Simulate an older v3 settings.json without googleDriveExtraFolders
            File.WriteAllText(
                Path.Combine(baseDir, "settings.json"),
                "{\"settingsSchemaVersion\":3,\"googleDriveAutoBackupEnabled\":true}");

            Settings.Load(baseDir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.Contains(@"%USERPROFILE%\Documents", Settings.Current.GoogleDriveExtraFolders);
            Assert.Contains(@"%USERPROFILE%\Saved Games", Settings.Current.GoogleDriveExtraFolders);
            Assert.Contains(@"%USERPROFILE%\AppData\LocalLow", Settings.Current.GoogleDriveExtraFolders);
            Assert.Contains(@"C:\Program Files (x86)\Steam\userdata", Settings.Current.GoogleDriveExtraFolders);
            Assert.True(Settings.Current.LocalAiPcToolsEnabled);
            Assert.True(Settings.Current.LocalAiDesktopControlEnabled);
            Assert.False(Settings.Current.LocalAiDesktopControlFullAuto);

            // User explicitly removes all folders and disables PC/Desktop tools -> reloading must preserve opt-outs
            Settings.Current.GoogleDriveExtraFolders.Clear();
            Settings.Current.LocalAiPcToolsEnabled = false;
            Settings.Current.LocalAiDesktopControlEnabled = false;
            Settings.Save();

            Settings.Load(baseDir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.Empty(Settings.Current.GoogleDriveExtraFolders);
            Assert.False(Settings.Current.LocalAiPcToolsEnabled);
            Assert.False(Settings.Current.LocalAiDesktopControlEnabled);
            Assert.False(Settings.Current.LocalAiDesktopControlFullAuto);
        }

        [Fact]
        public async Task GoogleDriveBackup_SupportsCustomExtraFolders_SkipsCaches_AndRestoresToOriginalPath()
        {
            string workspaceDir = Path.Combine(_tempRoot, "GFNUnchained_CustomBackup");
            string customDocsDir = Path.Combine(_tempRoot, "MockC", "Users", "kiosk", "Documents");
            string customSavedGamesDir = Path.Combine(_tempRoot, "MockC", "Users", "kiosk", "Saved Games");

            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(Path.Combine(customDocsDir, "Witcher3"));
            Directory.CreateDirectory(Path.Combine(customDocsDir, "GPUCache"));
            Directory.CreateDirectory(Path.Combine(customSavedGamesDir, "CD Projekt Red"));

            File.WriteAllText(Path.Combine(workspaceDir, "settings.json"), "{\"settingsSchemaVersion\":4}");
            string witcherSave = Path.Combine(customDocsDir, "Witcher3", "ManualSave_1.sav");
            string cacheJunk = Path.Combine(customDocsDir, "GPUCache", "blob.bin");
            string cpSave = Path.Combine(customSavedGamesDir, "CD Projekt Red", "sav.dat");

            File.WriteAllText(witcherSave, "geralt-level-35");
            File.WriteAllText(cacheJunk, "should-be-skipped");
            File.WriteAllText(cpSave, "v-night-city");

            // Validate dangerous path rejections vs valid save folders
            Assert.False(GoogleDriveBackupService.TryValidateCustomFolderPath(@"C:\", workspaceDir, out _, out _));
            Assert.False(GoogleDriveBackupService.TryValidateCustomFolderPath(@"C:\Windows", workspaceDir, out _, out _));
            Assert.False(GoogleDriveBackupService.TryValidateCustomFolderPath(Path.Combine(workspaceDir, "PortableApps"), workspaceDir, out _, out _));
            Assert.True(GoogleDriveBackupService.TryValidateCustomFolderPath(@"%APPDATA%\EldenRing", workspaceDir, out string norm, out _));
            Assert.Equal(@"%APPDATA%\EldenRing", norm);

            // Drive folder names are deterministic and distinct
            string docsDriveName = GoogleDriveBackupService.GetCustomFolderDriveName(customDocsDir);
            string savedDriveName = GoogleDriveBackupService.GetCustomFolderDriveName(customSavedGamesDir);
            Assert.NotEqual(docsDriveName, savedDriveName);

            GoogleDriveAuth.SaveStore(workspaceDir, new GoogleDriveTokenStore
            {
                ClientId = "cid",
                RefreshToken = "rt",
                AccessToken = "valid-token",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1).ToString("O")
            });

            var extraFolders = new List<string> { customDocsDir, customSavedGamesDir };
            var handler = new FakeGoogleDriveHandler();
            using (var http = new HttpClient(handler))
            {
                var driveClient = new GoogleDriveClient(http, "https://mock.local/drive/v3", "https://mock.local/upload/drive/v3");

                // 1. Initial backup uploads Profile + 2 custom folders (3 targets total)
                BackupRunResult run1 = await GoogleDriveBackupService.BackupAsync(
                    workspaceDir, force: false, CancellationToken.None, snapshotsToKeepOverride: 3,
                    driveClient: driveClient, extraFoldersOverride: extraFolders);
                Assert.Equal(3, run1.UploadedTargets);
                Assert.Contains($"CustomFolders/{docsDriveName}", run1.UploadedNames);
                Assert.Contains($"CustomFolders/{savedDriveName}", run1.UploadedNames);

                // 2. Unchanged second run skips all 3 targets
                BackupRunResult run2 = await GoogleDriveBackupService.BackupAsync(
                    workspaceDir, force: false, CancellationToken.None, snapshotsToKeepOverride: 3,
                    driveClient: driveClient, extraFoldersOverride: extraFolders);
                Assert.Equal(0, run2.UploadedTargets);
                Assert.Equal(3, run2.SkippedTargets);

                // 3. Delete custom saves + cache junk locally, then restore
                File.Delete(witcherSave);
                File.Delete(cacheJunk);
                File.Delete(cpSave);

                RestoreRunResult restored = await GoogleDriveBackupService.RestoreAsync(
                    workspaceDir, onlyIfMissingOrOlder: true, CancellationToken.None,
                    driveClient: driveClient, extraFoldersOverride: extraFolders);

                Assert.True(File.Exists(witcherSave));
                Assert.Equal("geralt-level-35", File.ReadAllText(witcherSave));
                Assert.True(File.Exists(cpSave));
                Assert.Equal("v-night-city", File.ReadAllText(cpSave));
                Assert.False(File.Exists(cacheJunk)); // GPUCache was excluded from backup
                Assert.True(restored.RestoredFiles >= 2);

                // 4. Removing customSavedGamesDir prevents it from restoring again
                File.Delete(cpSave);
                var onlyDocs = new List<string> { customDocsDir };
                await GoogleDriveBackupService.RestoreAsync(
                    workspaceDir, onlyIfMissingOrOlder: true, CancellationToken.None,
                    driveClient: driveClient, extraFoldersOverride: onlyDocs);
                Assert.False(File.Exists(cpSave));
            }
        }

        [Fact]
        public void SystemMonitor_CalculateCpuUsagePercent_ComputesAccurateDeltaAndClamps()
        {
            // kernel includes idle: dIdle=600, dKernel=800, dUser=200 => dTotal=1000, dBusy=400 => 40.0%
            double pct = SystemMonitor.CalculateCpuUsagePercent(
                prevIdle: 1000, prevKernel: 2000, prevUser: 500,
                currIdle: 1600, currKernel: 2800, currUser: 700);
            Assert.Equal(40.0, pct, 2);

            // Full idle => 0%
            Assert.Equal(0.0, SystemMonitor.CalculateCpuUsagePercent(100, 100, 0, 500, 500, 0), 2);

            // Full busy => 100%
            Assert.Equal(100.0, SystemMonitor.CalculateCpuUsagePercent(100, 100, 0, 100, 300, 200), 2);

            // Zero delta or counter wrap => 0% safely
            Assert.Equal(0.0, SystemMonitor.CalculateCpuUsagePercent(500, 500, 500, 500, 500, 500), 2);
            Assert.Equal(0.0, SystemMonitor.CalculateCpuUsagePercent(500, 500, 500, 400, 500, 500), 2);
        }

        [Fact]
        public void SystemMonitor_TryParseNvidiaSmiCsv_ParsesSingleMultiGpuAndNaFields()
        {
            // Multi-GPU output: should pick the GPU with the largest total VRAM
            string multiCsv =
                "NVIDIA T4, 12, 1024, 16384\n" +
                "NVIDIA GeForce RTX 4080, 67, 6144, 24576\n";
            Assert.True(SystemMonitor.TryParseNvidiaSmiCsv(multiCsv, out GpuMetrics gpu));
            Assert.Equal("NVIDIA GeForce RTX 4080", gpu.Name);
            Assert.True(gpu.HasUsage);
            Assert.Equal(67.0, gpu.UsagePercent, 1);
            Assert.Equal(6144UL * 1024UL * 1024UL, gpu.VramUsedBytes);
            Assert.Equal(24576UL * 1024UL * 1024UL, gpu.VramTotalBytes);
            Assert.Equal("6.0 / 24.0 GB", SystemMonitor.FormatVramPair(gpu.VramUsedBytes, gpu.VramTotalBytes));
            Assert.Equal(25.0, gpu.VramUsagePercent, 1);

            // vGPU with [Not Supported] utilization still reports name and VRAM
            string naCsv = "NVIDIA L40G, [Not Supported], 4096, 24576";
            Assert.True(SystemMonitor.TryParseNvidiaSmiCsv(naCsv, out GpuMetrics naGpu));
            Assert.Equal("NVIDIA L40G", naGpu.Name);
            Assert.False(naGpu.HasUsage);
            Assert.Equal("4.0 / 24.0 GB", SystemMonitor.FormatVramPair(naGpu.VramUsedBytes, naGpu.VramTotalBytes));

            Assert.False(SystemMonitor.TryParseNvidiaSmiCsv("   \n", out _));
        }

        [Fact]
        public void SystemMonitor_AggregateAndSelectTopProcesses_GroupsByNameAndSortsByCpuThenRam()
        {
            var raw = new List<ProcessResourceInfo>
            {
                new ProcessResourceInfo { Pid = 1, Name = "waterfox", CpuPercent = 2.5, MemoryBytes = 400L * 1024 * 1024 },
                new ProcessResourceInfo { Pid = 2, Name = "waterfox", CpuPercent = 1.5, MemoryBytes = 600L * 1024 * 1024 },
                new ProcessResourceInfo { Pid = 3, Name = "cs2", CpuPercent = 38.2, MemoryBytes = 3200L * 1024 * 1024 },
                new ProcessResourceInfo { Pid = 4, Name = "steam", CpuPercent = 0.0, MemoryBytes = 500L * 1024 * 1024 },
                new ProcessResourceInfo { Pid = 5, Name = "notepad++", CpuPercent = 0.0, MemoryBytes = 40L * 1024 * 1024 }
            };

            List<ProcessResourceInfo> top = SystemMonitor.AggregateAndSelectTopProcesses(raw, maxCount: 3);
            Assert.Equal(3, top.Count);
            Assert.Equal("cs2", top[0].DisplayName);
            Assert.Equal("waterfox (2)", top[1].DisplayName);
            Assert.Equal(4.0, top[1].CpuPercent, 1);
            Assert.Equal(1000L * 1024 * 1024, top[1].MemoryBytes);
            Assert.Equal("steam", top[2].DisplayName);
        }

        [Fact]
        public void SystemMonitor_FormatSpecsSummary_AndLifecycleDisposeCleanly()
        {
            var snapshot = new SystemSpecsSnapshot
            {
                OsDescription = "Windows 11 Pro (23H2, Build 22631)",
                CpuName = "AMD Ryzen Threadripper PRO 5975WX",
                PhysicalCores = 8,
                LogicalThreads = 16,
                CpuUsagePercent = 21.4,
                Gpu = new GpuMetrics
                {
                    Name = "NVIDIA GeForce RTX 4080",
                    HasUsage = true,
                    UsagePercent = 54.0,
                    VramUsedBytes = 8UL * 1024 * 1024 * 1024,
                    VramTotalBytes = 24UL * 1024 * 1024 * 1024,
                    Source = "NVML"
                },
                RamUsedBytes = 12UL * 1024 * 1024 * 1024,
                RamTotalBytes = 32UL * 1024 * 1024 * 1024,
                RamUsagePercent = 37.5,
                WorkspaceDriveSummary = "Drive I: 492.7 GB free / 500.0 GB",
                TopProcesses = new List<ProcessResourceInfo>
                {
                    new ProcessResourceInfo { Name = "cs2", CpuPercent = 34.5, MemoryBytes = 4L * 1024 * 1024 * 1024 }
                }
            };

            string summary = SystemMonitor.FormatSpecsSummary(snapshot);
            Assert.Contains("GFN Unchained — System Specs", summary);
            Assert.Contains("AMD Ryzen Threadripper PRO 5975WX (8C / 16T) — 21.4%", summary);
            Assert.Contains("NVIDIA GeForce RTX 4080 — 54%", summary);
            Assert.Contains("VRAM  : 8.0 / 24.0 GB (33%)", summary);
            Assert.Contains("RAM   : 12.0 / 32.0 GB (38%)", summary);
            Assert.Contains("cs2 (34.5%, 4.00 GB)", summary);

            // Live cross-platform capture + idempotent dispose never throws
            using (var monitor = new SystemMonitor())
            {
                monitor.PrimeBaselines();
                SystemSpecsSnapshot live = monitor.CaptureSnapshot(_tempRoot, maxProcesses: 5);
                Assert.NotNull(live);
                Assert.True(live.LogicalThreads >= 1);
                Assert.NotNull(live.Gpu);
                Assert.NotNull(live.TopProcesses);
                monitor.Dispose();
                monitor.Dispose();
            }
        }

        [Fact]
        public void LocalAi_SettingsAndConfig_PersistUnrestrictedDefaultsAndOverrides()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_LocalAiSettings");
            Directory.CreateDirectory(baseDir);

            // Older settings.json without Local AI keys must hydrate defaults via [OnDeserializing]
            File.WriteAllText(
                Path.Combine(baseDir, "settings.json"),
                "{\"settingsSchemaVersion\":4,\"autoHideConsole\":true}");

            Settings.Load(baseDir);
            Assert.False(Settings.Current.LocalAiAutoStart);
            Assert.Equal(8080, Settings.Current.LocalAiPort);
            Assert.Equal(131072, Settings.Current.LocalAiContextSize);
            Assert.Equal(999, Settings.Current.LocalAiGpuLayers);
            Assert.Equal(LocalAiManager.DefaultLlamaCppCudaUrl, Settings.Current.LocalAiLlamaCppUrl);
            Assert.Equal(LocalAiManager.DefaultCudaRuntimeUrl, Settings.Current.LocalAiCudaRuntimeUrl);
            Assert.Equal(LocalAiManager.DefaultModelUrl, Settings.Current.LocalAiModelUrl);
            Assert.Equal(LocalAiManager.DefaultMmprojUrl, Settings.Current.LocalAiMmprojUrl);
            Assert.Equal(LocalAiManager.DefaultMtpUrl, Settings.Current.LocalAiMtpUrl);
            Assert.Equal(string.Empty, Settings.Current.LocalAiModelPath);
            Assert.Equal(LocalAiManager.DefaultSystemPrompt, Settings.Current.LocalAiSystemPrompt);

            // Customize settings (including uncensored/abliterated GGUF override and custom prompt)
            Settings.Current.LocalAiAutoStart = true;
            Settings.Current.LocalAiPort = 8181;
            Settings.Current.LocalAiContextSize = 131072;
            Settings.Current.LocalAiGpuLayers = 999;
            Settings.Current.LocalAiModelUrl = "https://huggingface.co/mradermacher/Huihui-Qwen3-Coder-30B-A3B-Instruct-abliterated-GGUF/resolve/main/Huihui-Qwen3-Coder-30B-A3B-Instruct-abliterated.Q8_0.gguf";
            Settings.Current.LocalAiSystemPrompt = "Direct unrestricted coding assistant.";
            Settings.Save();
            LocalAiManager.SaveConfig(baseDir, Settings.Current);

            // Verify settings.json round-trip
            Settings.Load(baseDir);
            Assert.True(Settings.Current.LocalAiAutoStart);
            Assert.Equal(8181, Settings.Current.LocalAiPort);
            Assert.Equal(131072, Settings.Current.LocalAiContextSize);
            Assert.Equal("Direct unrestricted coding assistant.", Settings.Current.LocalAiSystemPrompt);

            // Verify LocalAI\config.json and LocalAI\webui-config.json
            LocalAiConfig savedCfg = LocalAiManager.LoadConfig(baseDir);
            Assert.NotNull(savedCfg);
            Assert.True(savedCfg.AutoStart);
            Assert.Equal(8181, savedCfg.Port);
            Assert.Equal(131072, savedCfg.ContextSize);
            Assert.Equal("Direct unrestricted coding assistant.", savedCfg.SystemPrompt);

            string webUiJson = File.ReadAllText(LocalAiManager.GetWebUiConfigPath(baseDir));
            Assert.Contains("\"systemMessage\":\"Direct unrestricted coding assistant.\"", webUiJson);
            Assert.Contains("\"max_tokens\":-1", webUiJson);
            Assert.Contains("\"theme\":\"dark\"", webUiJson);

            // Verify custom URL resolves a clean GGUF filename under LocalAI\models\
            string resolvedCustomUrlPath = LocalAiManager.ResolveModelPath(baseDir, string.Empty, Settings.Current.LocalAiModelUrl);
            Assert.Equal(
                Path.Combine(baseDir, "LocalAI", "models", "Huihui-Qwen3-Coder-30B-A3B-Instruct-abliterated.Q8_0.gguf"),
                resolvedCustomUrlPath);

            // Verify explicit local path override wins over URL
            string explicitOverride = Path.Combine(baseDir, "custom-abliterated.gguf");
            Assert.Equal(explicitOverride, LocalAiManager.ResolveModelPath(baseDir, explicitOverride, Settings.Current.LocalAiModelUrl));
        }

        [Fact]
        public void LocalAi_BuildServerArgumentsAndCherryStudioLaunchPlan_UseUnrestrictedCudaAndPersistentChatData()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_LocalAiArgs");
            string mockHome = Path.Combine(_tempRoot, "MockUserHome");
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(mockHome);

            string modelPath = LocalAiManager.GetDefaultModelPath(baseDir);
            string mmprojPath = LocalAiManager.GetDefaultMmprojPath(baseDir);
            string mtpPath = LocalAiManager.GetDefaultMtpPath(baseDir);
            string webUiConfig = LocalAiManager.GetWebUiConfigPath(baseDir);
            string logFile = LocalAiManager.GetServerLogPath(baseDir);

            string args = LocalAiManager.BuildServerArguments(
                modelPath,
                port: 8080,
                contextSize: 131072,
                gpuLayers: 999,
                webUiConfigPath: webUiConfig,
                logFilePath: logFile,
                mmprojPath: mmprojPath,
                enableHybridFit: false,
                offloadPleToCpu: true,
                enableEmbeddedMtp: false,
                mtpPath: mtpPath);

            Assert.Contains($"-m \"{modelPath}\"", args);
            Assert.Contains($"--mmproj \"{mmprojPath}\"", args);
            Assert.Contains("--alias \"Qwen4-35B-A3B-Uncensored\"", args);
            Assert.Contains("--host 127.0.0.1", args);
            Assert.Contains("--port 8080", args);
            Assert.Contains("-ngl 999", args);
            Assert.Contains("-fa on", args);
            Assert.Contains("-c 131072", args);
            Assert.Contains("-n -1", args);
            Assert.Contains("--jinja", args);
            Assert.Contains("--reasoning-format deepseek", args);
            Assert.Contains("--load-mode mmap --lazy-mode on -ot per_layer_token_embd=CPU --temp 1.0 --top-p 0.95 --top-k 20", args);
            Assert.Contains($"-md \"{mtpPath}\" --spec-type draft-mtp --spec-draft-n-max 3", args);
            Assert.Contains($"--ui-config-file \"{webUiConfig}\"", args);
            Assert.Contains($"--log-file \"{logFile}\"", args);

            // Portable Cherry Studio persistent layout & launch StartInfo (must be UTF-8 without BOM for Node/Electron JSON.parse)
            CherryStudioConfigurator.EnsurePersistentDataLayout(baseDir, mockHome);
            string bootCfgPath = CherryStudioConfigurator.GetBootConfigPath(mockHome);
            Assert.True(File.Exists(bootCfgPath));
            byte[] bootCfgBytes = File.ReadAllBytes(bootCfgPath);
            Assert.True(bootCfgBytes.Length > 0 && bootCfgBytes[0] == (byte)'{', "boot-config.json must not have a UTF-8 BOM");
            string bootCfgJson = Encoding.UTF8.GetString(bootCfgBytes);
            Assert.Contains("app.user_data_path", bootCfgJson);
            Assert.Contains("chat-data", bootCfgJson);

            ProcessStartInfo launchPsi = CherryStudioConfigurator.BuildLaunchStartInfo(baseDir);
            Assert.Equal(CherryStudioConfigurator.GetChatAppExePath(baseDir), launchPsi.FileName);
            Assert.Equal(CherryStudioConfigurator.GetChatAppDir(baseDir), launchPsi.WorkingDirectory);
            Assert.Equal(CherryStudioConfigurator.GetChatAppDir(baseDir), launchPsi.EnvironmentVariables["PORTABLE_EXECUTABLE_DIR"]);
        }

        [Fact]
        public async Task LocalAi_InstallAsync_DownloadsSingleAllInOneModelMmprojCherryStudioCleansLegacyModelsAndProbesHealth()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_LocalAiInstall");
            string desktopDir = Path.Combine(_tempRoot, "LocalAiDesktop");
            string mockHome = Path.Combine(_tempRoot, "MockHomeInstall");
            Directory.CreateDirectory(baseDir);
            Directory.CreateDirectory(desktopDir);
            Directory.CreateDirectory(mockHome);

            // Seed old Qwen3.5-27B GGUF + legacy LocalAI\vision\ folder to verify automatic cleanup reclaims space
            string oldModelFile = Path.Combine(baseDir, "LocalAI", "models", "Huihui-Qwen3.5-27B-abliterated.Q8_0.gguf");
            string oldVisionFile = Path.Combine(baseDir, "LocalAI", "vision", "Qwen2.5-VL-3B-Instruct-Q4_K_M.gguf");
            Directory.CreateDirectory(Path.GetDirectoryName(oldModelFile));
            Directory.CreateDirectory(Path.GetDirectoryName(oldVisionFile));
            File.WriteAllText(oldModelFile, "old-qwen35-27b-model");
            File.WriteAllText(oldVisionFile, "old-separate-vision-model");

            byte[] llamaZip;
            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var w = new StreamWriter(archive.CreateEntry("llama-server.exe").Open()))
                        w.Write("fake-llama-server-binary");
                    using (var w = new StreamWriter(archive.CreateEntry("ggml-cuda.dll").Open()))
                        w.Write("fake-cuda-backend");
                    using (var w = new StreamWriter(archive.CreateEntry("../../evil.dll").Open()))
                        w.Write("should-be-blocked");
                }
                llamaZip = ms.ToArray();
            }

            byte[] cudartZip = CreateZipWithFile("cudart64_12.dll", "fake-cudart-dll");
            byte[] cherryPortableBytes = Encoding.UTF8.GetBytes("MZ-MOCK-CHERRY-STUDIO-PORTABLE-EXE");
            byte[] modelBytes = Encoding.UTF8.GetBytes("GGUF-MOCK-DEALIGNAI-QWEN4-35B-A3B-Q6_K");
            byte[] mmprojBytes = Encoding.UTF8.GetBytes("GGUF-MOCK-DEALIGNAI-QWEN4-MMPROJ-BF16");
            byte[] mtpBytes = Encoding.UTF8.GetBytes("GGUF-MOCK-DEALIGNAI-QWEN4-MTP-Q8_0");

            var routes = new Dictionary<string, byte[]>
            {
                ["/llama-cuda.zip"] = llamaZip,
                ["/cudart-cuda.zip"] = cudartZip,
                ["/Cherry-Studio-portable.exe"] = cherryPortableBytes,
                ["/DealignAI-Qwen4-35B-A3B-Uncensored-Q6_K.gguf"] = modelBytes,
                ["/DealignAI-Qwen4-35B-A3B-mmproj-BF16.gguf"] = mmprojBytes,
                ["/DealignAI-Qwen4-35B-A3B-mtp-Q8_0.gguf"] = mtpBytes,
                ["/health"] = Encoding.UTF8.GetBytes("{\"status\":\"ok\"}")
            };

            using (var server = new MiniHttpServer(routes))
            using (var http = new HttpClient())
            {
                var settings = new Settings
                {
                    LocalAiAutoStart = true,
                    LocalAiPort = 8080,
                    LocalAiMcpPort = 8095,
                    LocalAiContextSize = 131072,
                    LocalAiGpuLayers = 999,
                    LocalAiLlamaCppUrl = $"{server.BaseUrl}/llama-cuda.zip",
                    LocalAiCudaRuntimeUrl = $"{server.BaseUrl}/cudart-cuda.zip",
                    LocalAiChatAppUrl = $"{server.BaseUrl}/Cherry-Studio-portable.exe",
                    LocalAiModelUrl = $"{server.BaseUrl}/DealignAI-Qwen4-35B-A3B-Uncensored-Q6_K.gguf",
                    LocalAiMmprojUrl = $"{server.BaseUrl}/DealignAI-Qwen4-35B-A3B-mmproj-BF16.gguf",
                    LocalAiMtpUrl = $"{server.BaseUrl}/DealignAI-Qwen4-35B-A3B-mtp-Q8_0.gguf",
                    LocalAiModelPath = string.Empty,
                    LocalAiSystemPrompt = "Unrestricted test prompt"
                };

                Assert.False(LocalAiManager.IsInstalled(baseDir, settings));
                Assert.False(LocalAiManager.IsVisionProjectorPresent(baseDir, settings));
                Assert.False(LocalAiManager.IsMtpDraftPresent(baseDir, settings));
                Assert.False(LocalAiManager.ShouldAutoStartOnBoot(baseDir, settings));

                File.WriteAllText(Path.Combine(desktopDir, LocalAiManager.ShortcutFileName), "mock-lnk");

                await LocalAiManager.InstallAsync(
                    baseDir,
                    settings,
                    progress: null,
                    CancellationToken.None,
                    httpClient: http,
                    desktopDirectoryOverride: desktopDir,
                    userHomeOverride: mockHome);

                Assert.True(LocalAiManager.IsInstalled(baseDir, settings));
                Assert.True(LocalAiManager.IsVisionProjectorPresent(baseDir, settings));
                Assert.True(LocalAiManager.IsMtpDraftPresent(baseDir, settings));
                Assert.True(LocalAiManager.ShouldAutoStartOnBoot(baseDir, settings));
                Assert.True(File.Exists(Path.Combine(baseDir, "LocalAI", "bin", "llama-server.exe")));
                Assert.True(File.Exists(Path.Combine(baseDir, "LocalAI", "bin", "cudart64_12.dll")));
                Assert.False(File.Exists(Path.Combine(baseDir, "evil.dll")));
                Assert.Equal(cherryPortableBytes, File.ReadAllBytes(CherryStudioConfigurator.GetChatAppExePath(baseDir)));
                List<string> installedShards = LocalAiManager.ResolveModelShardPaths(baseDir, settings.LocalAiModelPath, settings.LocalAiModelUrl);
                Assert.Single(installedShards);
                Assert.Equal(modelBytes, File.ReadAllBytes(installedShards[0]));
                Assert.Equal(mmprojBytes, File.ReadAllBytes(LocalAiManager.ResolveMmprojPath(baseDir, settings.LocalAiModelPath, settings.LocalAiModelUrl, settings.LocalAiMmprojUrl)));
                Assert.Equal(mtpBytes, File.ReadAllBytes(LocalAiManager.ResolveMtpPath(baseDir, settings.LocalAiModelPath, settings.LocalAiModelUrl, settings.LocalAiMtpUrl)));

                // Old duplicate GGUF and legacy LocalAI\vision\ directory were automatically cleaned up
                Assert.False(File.Exists(oldModelFile));
                Assert.False(Directory.Exists(LocalAiManager.GetLegacyVisionDir(baseDir)));

                Assert.True(Directory.Exists(CherryStudioConfigurator.GetChatDataDir(baseDir)));
                Assert.True(File.Exists(CherryStudioConfigurator.GetPresetJsonPath(baseDir)));
                Assert.True(File.Exists(CherryStudioConfigurator.GetMcpImportJsonPath(baseDir)));
                Assert.True(File.Exists(LocalAiManager.GetConfigPath(baseDir)));
                Assert.True(File.Exists(Path.Combine(baseDir, "DesktopShortcuts", LocalAiManager.ShortcutFileName + ".bak")));

                // Second install call reuses cached artifacts with 0 HTTP requests
                int hitsBefore = server.RequestCount;
                await LocalAiManager.InstallAsync(
                    baseDir,
                    settings,
                    progress: null,
                    CancellationToken.None,
                    httpClient: http,
                    desktopDirectoryOverride: desktopDir,
                    userHomeOverride: mockHome);
                Assert.Equal(hitsBefore, server.RequestCount);

                // Health endpoint probe
                LocalAiServerState? probed = await LocalAiManager.ProbeHealthEndpointAsync(server.BaseUrl, CancellationToken.None, http);
                Assert.Equal(LocalAiServerState.Ready, probed);
            }
        }

        [Fact]
        public async Task LocalAi_DownloadFileWithResumeAsync_ResumesPartialFileViaHttp206_AndDetectsLoading503()
        {
            byte[] fullPayload = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
            string destPath = Path.Combine(_tempRoot, "resumed-model.gguf");
            File.WriteAllBytes(destPath + ".part", fullPayload.Take(10).ToArray());

            var handler = new RangeAndHealthHandler(fullPayload);
            using (var http = new HttpClient(handler))
            {
                await LocalAiManager.DownloadFileWithResumeAsync(
                    http,
                    "https://mock.local/model.gguf",
                    destPath,
                    "model.gguf",
                    stageIndex: 1,
                    totalStages: 1,
                    progress: null,
                    CancellationToken.None);

                Assert.Equal(10, handler.RequestedRangeFrom);
                Assert.Equal(fullPayload, File.ReadAllBytes(destPath));
                Assert.False(File.Exists(destPath + ".part"));

                LocalAiServerState? loadingState = await LocalAiManager.ProbeHealthEndpointAsync(
                    "https://mock.local",
                    CancellationToken.None,
                    http);
                Assert.Equal(LocalAiServerState.LoadingModel, loadingState);
            }
        }

        [Fact]
        public void CherryStudioConfigurator_AppliesProviderModelWebSearchPromptAndMcpToSqliteDatabase()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_CherryDb");
            string dbPath = CherryStudioConfigurator.GetDatabasePath(baseDir);
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath));

            // Create a real SQLite database matching Cherry Studio v2.2.8 Drizzle schema
            Assert.Equal(0, CherryStudioConfigurator.NativeSqlite.OpenOrCreate(dbPath, out IntPtr db));
            try
            {
                CherryStudioConfigurator.NativeSqlite.ExecuteOrThrow(db, @"
CREATE TABLE user_provider (
    provider_id TEXT PRIMARY KEY,
    preset_provider_id TEXT,
    name TEXT NOT NULL,
    logo_key TEXT,
    endpoint_configs TEXT,
    default_chat_endpoint TEXT,
    api_keys TEXT,
    auth_config TEXT,
    provider_settings TEXT,
    is_enabled INTEGER NOT NULL DEFAULT 0,
    order_key TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE TABLE user_model (
    id TEXT PRIMARY KEY,
    provider_id TEXT NOT NULL,
    model_id TEXT NOT NULL,
    preset_model_id TEXT,
    name TEXT,
    ""group"" TEXT,
    capabilities TEXT,
    input_modalities TEXT,
    input_modalities_explicit INTEGER NOT NULL DEFAULT 0,
    output_modalities TEXT,
    endpoint_types TEXT,
    context_window INTEGER,
    supports_streaming INTEGER,
    reasoning TEXT,
    is_enabled INTEGER NOT NULL DEFAULT 1,
    is_hidden INTEGER NOT NULL DEFAULT 0,
    is_deprecated INTEGER NOT NULL DEFAULT 0,
    order_key TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE TABLE preference (
    scope TEXT NOT NULL DEFAULT 'default',
    ""key"" TEXT NOT NULL,
    value TEXT,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (scope, ""key"")
);
CREATE TABLE mcp_server (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    type TEXT,
    description TEXT,
    base_url TEXT,
    long_running INTEGER,
    timeout INTEGER,
    sort_order INTEGER DEFAULT 0,
    is_active INTEGER NOT NULL DEFAULT 0,
    install_source TEXT,
    is_trusted INTEGER,
    trusted_at INTEGER,
    installed_at INTEGER,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);
CREATE TABLE assistant (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    prompt TEXT NOT NULL DEFAULT '',
    emoji TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    model_id TEXT,
    settings TEXT NOT NULL,
    order_key TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    deleted_at INTEGER
);
CREATE TABLE assistant_mcp_server (
    assistant_id TEXT NOT NULL,
    mcp_server_id TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (assistant_id, mcp_server_id)
);
INSERT INTO assistant (id, name, prompt, emoji, description, model_id, settings, order_key, created_at, updated_at)
VALUES ('asst-1', 'Cherie', '', '😀', '', NULL, '{}', 'a0', 1000, 1000);");
            }
            finally
            {
                CherryStudioConfigurator.NativeSqlite.Close(db);
            }

            var settings = new Settings
            {
                LocalAiPort = 8080,
                LocalAiMcpPort = 8095,
                LocalAiContextSize = 131072,
                LocalAiSystemPrompt = "Unrestricted direct assistant prompt."
            };

            bool applied = CherryStudioConfigurator.ApplyDatabaseConfiguration(baseDir, settings);
            Assert.True(applied);

            Assert.Equal(0, CherryStudioConfigurator.NativeSqlite.OpenReadWrite(dbPath, out IntPtr verifyDb));
            try
            {
                string endpointCfg = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT endpoint_configs FROM user_provider WHERE provider_id = 'gfn-local-ai';");
                Assert.Contains("http://127.0.0.1:8080/v1", endpointCfg);
                Assert.Contains("openai-compatible", endpointCfg);
                Assert.Contains("\"reasoningFormat\":{\"type\":\"openai-chat\"}", endpointCfg);

                string modelName = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT model_id FROM user_model WHERE id = 'gfn-local-ai::Qwen4-35B-A3B-Uncensored';");
                Assert.Equal("Qwen4-35B-A3B-Uncensored", modelName);

                string modelCaps = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT capabilities FROM user_model WHERE id = 'gfn-local-ai::Qwen4-35B-A3B-Uncensored';");
                Assert.Contains("reasoning", modelCaps);
                Assert.Contains("image-recognition", modelCaps);
                Assert.Contains("function-call", modelCaps);

                string modelReasoning = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT reasoning FROM user_model WHERE id = 'gfn-local-ai::Qwen4-35B-A3B-Uncensored';");
                Assert.Contains("\"supportedEfforts\":[\"none\",\"low\",\"medium\",\"high\"]", modelReasoning);
                Assert.Contains("\"selectableEfforts\":[\"none\",\"low\",\"medium\",\"high\"]", modelReasoning);
                Assert.Contains("\"kind\":\"budget\"", modelReasoning);

                string defaultModelPref = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT value FROM preference WHERE scope='default' AND \"key\"='chat.default_model_id';");
                Assert.Equal("\"gfn-local-ai::Qwen4-35B-A3B-Uncensored\"", defaultModelPref);

                string webSearchProvider = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT value FROM preference WHERE scope='default' AND \"key\"='chat.web_search.default_search_keywords_provider';");
                Assert.Equal("\"duckduckgo\"", webSearchProvider);

                string autoWebSearch = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT value FROM preference WHERE scope='default' AND \"key\"='chat.web_search.model_tools_preferred';");
                Assert.Equal("true", autoWebSearch);

                string pinnedToolbar = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT value FROM preference WHERE scope='default' AND \"key\"='chat.input.toolbar.pinned_tools';");
                Assert.Contains("web-search", pinnedToolbar);

                string mcpUrl = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT base_url FROM mcp_server WHERE id='gfn-unchained-desktop-mcp' AND type='streamableHttp' AND is_active=1;");
                Assert.Equal("http://127.0.0.1:8095/mcp", mcpUrl);

                string linkedMcp = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT mcp_server_id FROM assistant_mcp_server WHERE assistant_id='asst-1';");
                Assert.Equal("gfn-unchained-desktop-mcp", linkedMcp);

                string prompt = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT prompt FROM assistant WHERE id='asst-1';");
                Assert.Contains("Unrestricted direct assistant prompt.", prompt);
                Assert.Contains(VmContextManager.LocalAiContextHeader, prompt);
                Assert.Contains(VmContextManager.RepoUrl, prompt);
                Assert.Contains("launch_app", prompt);

                string asstSettings = CherryStudioConfigurator.NativeSqlite.QuerySingleString(
                    verifyDb, "SELECT settings FROM assistant WHERE id='asst-1';");
                Assert.Contains("\"enableWebSearch\":true", asstSettings);
                Assert.Contains("\"mcpMode\":\"auto\"", asstSettings);
            }
            finally
            {
                CherryStudioConfigurator.NativeSqlite.Close(verifyDb);
            }
        }

        [Fact]
        public void LocalAi_DefaultModelIsAbliterated_PwshResolution_KeyParsing_AndEmergencyStopHotkey()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_Abliterated");
            Directory.CreateDirectory(baseDir);

            Assert.Contains("dealignai", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("UNCENSORED", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Qwen4-35B-A3B", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("b13584", LocalAiManager.DefaultLlamaCppCudaUrl, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".gguf", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".gguf", LocalAiManager.DefaultMmprojUrl, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".gguf", LocalAiManager.DefaultMtpUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultModelFileName),
                LocalAiManager.ResolveModelPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl));
            Assert.Equal(
                Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultMmprojFileName),
                LocalAiManager.ResolveMmprojPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl, LocalAiManager.DefaultMmprojUrl));
            Assert.Equal(
                Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultMtpFileName),
                LocalAiManager.ResolveMtpPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl, LocalAiManager.DefaultMtpUrl));

            // Legacy Qwen3-Coder, Qwen3.5, Huihui Qwen4, and Heavy 125B URLs are recognized for seamless migration
            Assert.True(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.LegacyStandardQwen3CoderUrl));
            Assert.True(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.LegacyAbliteratedQwen3CoderUrl));
            Assert.True(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.LegacyAbliteratedQwen35MoeUrl));
            Assert.True(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.LegacyAbliteratedQwen35Dense27BUrl));
            Assert.True(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.LegacyHuihuiQwen4Url));
            Assert.True(LocalAiManager.IsLegacyHeavyModelUrl(LocalAiManager.LegacyAbliteratedQwen35Heavy122BUrl));
            Assert.True(LocalAiManager.IsLegacyHeavyModelUrl(LocalAiManager.LegacyHeavyQwen38Url));
            Assert.True(LocalAiManager.IsLegacyLlamaCppUrl(LocalAiManager.LegacyLlamaCppB13269Url));
            Assert.False(LocalAiManager.IsLegacyDefaultModelUrl(LocalAiManager.DefaultModelUrl));

            // Schema v8 settings with Qwen3.5-27B + llama.cpp b13171 + 64K ctx auto-migrate to DealignAI Qwen4 Q6_K + b13584 + 128K on Load()
            File.WriteAllText(
                Path.Combine(baseDir, "settings.json"),
                $"{{\"settingsSchemaVersion\":8,\"localAiContextSize\":65536,\"localAiLlamaCppUrl\":\"{LocalAiManager.LegacyLlamaCppB13171Url}\",\"localAiCudaRuntimeUrl\":\"{LocalAiManager.LegacyCudaRuntimeB13171Url}\",\"localAiModelProfile\":\"fast-27b\",\"localAiModelUrl\":\"{LocalAiManager.LegacyAbliteratedQwen35Dense27BUrl}\",\"localAiMmprojUrl\":\"{LocalAiManager.LegacyAbliteratedQwen35Dense27BMmprojUrl}\"}}");
            Settings.Load(baseDir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.Equal(131072, Settings.Current.LocalAiContextSize);
            Assert.Equal(LocalAiManager.DefaultLlamaCppCudaUrl, Settings.Current.LocalAiLlamaCppUrl);
            Assert.Equal(LocalAiManager.DefaultCudaRuntimeUrl, Settings.Current.LocalAiCudaRuntimeUrl);
            Assert.Equal(LocalAiManager.FastModelProfileId, Settings.Current.LocalAiModelProfile);
            Assert.Equal(LocalAiManager.DefaultModelUrl, Settings.Current.LocalAiModelUrl);
            Assert.Equal(LocalAiManager.DefaultMmprojUrl, Settings.Current.LocalAiMmprojUrl);
            Assert.Equal(LocalAiManager.DefaultMtpUrl, Settings.Current.LocalAiMtpUrl);

            // MCP port never collides with llama-server port
            Assert.Equal(8081, LocalAiManager.ClampMcpPort(8080, 8080));
            Assert.Equal(8095, LocalAiManager.ClampMcpPort(8095, 8080));

            // Portable pwsh.exe resolution (never Windows inbox powershell.exe)
            string fakePwsh = Path.Combine(baseDir, "SilentApps", "Powershell", "pwsh.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(fakePwsh));
            File.WriteAllText(fakePwsh, "pwsh");

            ProcessStartInfo psi = LocalAiMcpServer.BuildShellCommandStartInfo(baseDir, "Get-Date");
            Assert.Equal(fakePwsh, psi.FileName);
            Assert.Contains("-EncodedCommand", psi.Arguments);
            Assert.DoesNotContain("powershell.exe", psi.FileName, StringComparison.OrdinalIgnoreCase);

            // Key combo parser & multimodal Vision request builder & output parser
            List<ushort> combo = DesktopAutomationEngine.ParseKeyCombo("Ctrl+Shift+T");
            Assert.Equal(new ushort[] { 0x11, 0x10, (ushort)'T' }, combo);

            string visionReqJson = DesktopAutomationEngine.BuildVisionChatRequestJson(
                "Qwen3.5-27B", "iVBORw0KGgo=", "Find Play button");
            Assert.Contains("\"model\":\"Qwen3.5-27B\"", visionReqJson);
            Assert.Contains("\"reasoning_effort\":\"none\"", visionReqJson);
            Assert.Contains("\"enable_thinking\":false", visionReqJson);
            Assert.Contains("data:image/png;base64,iVBORw0KGgo=", visionReqJson);

            VisionInspectResult parsedVision = DesktopAutomationEngine.ParseVisionOutput(
                "```json\n{\"summary\":\"Steam launcher\",\"elements\":[{\"label\":\"Play\",\"type\":\"button\",\"x\":100,\"y\":50}]}\n```",
                new ScreenBounds { X = 200, Y = 100, Width = 800, Height = 600 },
                "Qwen3.5-27B");
            Assert.Equal("Steam launcher", parsedVision.Summary);
            Assert.Single(parsedVision.Elements);
            Assert.Equal(300, parsedVision.Elements[0].X); // 200 + 100 screen offset
            Assert.Equal(150, parsedVision.Elements[0].Y); // 100 + 50 screen offset

            // Emergency Stop hotkey (Ctrl+Alt+Esc) classification
            Assert.Equal(
                SessionHotkeyAction.EmergencyStopAi,
                HotkeyService.ClassifyKeyDown(0x1B, ctrlDown: true, altDown: true, shiftDown: false, winDown: false));
            Assert.Equal(
                SessionHotkeyAction.None,
                HotkeyService.ClassifyKeyDown(0x1B, ctrlDown: true, altDown: false, shiftDown: false, winDown: false));
        }

        [Fact]
        public void LocalAi_SingleModel_Qwen4_MultiShardPleMtp_CleanupDeletesRetiredHeavy125B_AndMigratesV9()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_SingleModel");
            Directory.CreateDirectory(baseDir);

            // 1. DealignAI Qwen4-35B-A3B Q6_K (single GGUF + mmproj + MTP draft) constants, alias & path resolution
            Assert.Contains("dealignai", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Qwen4-35B-A3B", LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase);

            List<string> modelUrls = LocalAiManager.ExpandSplitGgufEntries(LocalAiManager.DefaultModelUrl);
            Assert.Single(modelUrls);

            string fastModelPath = LocalAiManager.ResolveModelPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl);
            string fastMmprojPath = LocalAiManager.ResolveMmprojPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl, LocalAiManager.DefaultMmprojUrl);
            string fastMtpPath = LocalAiManager.ResolveMtpPath(baseDir, string.Empty, LocalAiManager.DefaultModelUrl, LocalAiManager.DefaultMtpUrl);

            Assert.Equal(Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultModelFileName), fastModelPath);
            Assert.Equal(Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultMmprojFileName), fastMmprojPath);
            Assert.Equal(Path.Combine(baseDir, "LocalAI", "models", LocalAiManager.DefaultMtpFileName), fastMtpPath);
            Assert.Equal(LocalAiManager.DefaultModelAlias, LocalAiManager.DeriveModelAlias(fastModelPath));

            // Mismatched preset mmproj/MTP are rejected for custom non-preset GGUF URLs
            Assert.Null(LocalAiManager.ResolveMmprojPath(
                baseDir, string.Empty, "https://example.com/custom-model.gguf", LocalAiManager.DefaultMmprojUrl));
            Assert.Null(LocalAiManager.ResolveMtpPath(
                baseDir, string.Empty, "https://example.com/custom-model.gguf", LocalAiManager.DefaultMtpUrl));

            // 2. DealignAI Qwen4 uses PLE CPU offload + external -md MTP draft (no --fit) at 128K context
            var settings = new Settings();
            Assert.Equal(LocalAiManager.FastModelProfileId, settings.LocalAiModelProfile);
            Assert.Equal(131072, settings.LocalAiContextSize);
            Assert.False(LocalAiManager.ShouldUseHybridFit(settings, fastModelPath));
            Assert.True(LocalAiManager.ShouldOffloadPleToCpu(settings, fastModelPath));
            Assert.False(LocalAiManager.ShouldEnableEmbeddedMtp(settings, fastModelPath));

            string fastArgs = LocalAiManager.BuildServerArguments(
                fastModelPath, 8080, 131072, 999,
                mmprojPath: fastMmprojPath,
                enableHybridFit: false,
                offloadPleToCpu: true,
                enableEmbeddedMtp: false,
                mtpPath: fastMtpPath);
            Assert.DoesNotContain("--fit on", fastArgs);
            Assert.Contains("-c 131072", fastArgs);
            Assert.Contains("--load-mode mmap --lazy-mode on -ot per_layer_token_embd=CPU --temp 1.0 --top-p 0.95 --top-k 20", fastArgs);
            Assert.Contains($"-md \"{fastMtpPath}\" --spec-type draft-mtp --spec-draft-n-max 3", fastArgs);
            Assert.Contains("--alias \"Qwen4-35B-A3B-Uncensored\"", fastArgs);

            // 3. Presence check & cleanup deletes BOTH retired Huihui Qwen4 and retired Heavy 125B GGUFs
            Assert.Equal("None", LocalAiManager.BuildInstalledProfilesSummary(baseDir));
            string modelsDir = LocalAiManager.GetModelsDir(baseDir);
            Directory.CreateDirectory(modelsDir);

            File.WriteAllText(fastModelPath, "dealignai-qwen4-q6k");
            File.WriteAllText(fastMmprojPath, "dealignai-mmproj");
            File.WriteAllText(fastMtpPath, "dealignai-mtp");
            Assert.Equal("Qwen4-35B-A3B-Uncensored", LocalAiManager.BuildInstalledProfilesSummary(baseDir));

            string retiredHuihui1 = Path.Combine(modelsDir, "Qwen4-35B-A3B-Q8_0-00001-of-00002.gguf");
            string retiredHuihui2 = Path.Combine(modelsDir, "Qwen4-35B-A3B-Q8_0-00002-of-00002.gguf");
            string retiredFlash1 = Path.Combine(modelsDir, "Qwen3.8-Flash-Next-UD-IQ4_XS-00001-of-00003.gguf");
            string retiredFlash2 = Path.Combine(modelsDir, "Qwen3.8-Flash-Next-UD-IQ4_XS-00002-of-00003.gguf");
            string retiredFlash3 = Path.Combine(modelsDir, "Qwen3.8-Flash-Next-UD-IQ4_XS-00003-of-00003.gguf");
            string retiredFlashMmproj = Path.Combine(modelsDir, "mmproj-Qwen3.8-Flash-Next-BF16.gguf");
            File.WriteAllText(retiredHuihui1, "huihui-1");
            File.WriteAllText(retiredHuihui2, "huihui-2");
            File.WriteAllText(retiredFlash1, "flash-1");
            File.WriteAllText(retiredFlash2, "flash-2");
            File.WriteAllText(retiredFlash3, "flash-3");
            File.WriteAllText(retiredFlashMmproj, "flash-mmproj");

            string legacyVisionDir = LocalAiManager.GetLegacyVisionDir(baseDir);
            Directory.CreateDirectory(legacyVisionDir);
            File.WriteAllText(Path.Combine(legacyVisionDir, "old-vl.gguf"), "old-vl");

            int removed = LocalAiManager.CleanupOldUnusedModels(baseDir, fastModelPath, fastMmprojPath, fastMtpPath);
            Assert.True(removed >= 6);
            Assert.True(File.Exists(fastModelPath));
            Assert.True(File.Exists(fastMmprojPath));
            Assert.True(File.Exists(fastMtpPath));
            Assert.False(File.Exists(retiredHuihui1));
            Assert.False(File.Exists(retiredHuihui2));
            Assert.False(File.Exists(retiredFlash1));
            Assert.False(File.Exists(retiredFlash2));
            Assert.False(File.Exists(retiredFlash3));
            Assert.False(File.Exists(retiredFlashMmproj));
            Assert.False(Directory.Exists(legacyVisionDir));

            // 4. Schema v9 settings with retired Heavy Qwen3.8-Flash-Next 125B + b13269 + 64K auto-migrate to DealignAI Qwen4 Q6_K + b13584 + 128K on Load()
            File.WriteAllText(
                Path.Combine(baseDir, "settings.json"),
                $"{{\"settingsSchemaVersion\":9,\"localAiContextSize\":65536,\"localAiLlamaCppUrl\":\"{LocalAiManager.LegacyLlamaCppB13269Url}\",\"localAiCudaRuntimeUrl\":\"{LocalAiManager.LegacyCudaRuntimeB13269Url}\",\"localAiModelProfile\":\"heavy-qwen38-125b\",\"localAiModelUrl\":\"{LocalAiManager.LegacyHeavyQwen38Url}\",\"localAiMmprojUrl\":\"{LocalAiManager.LegacyHeavyQwen38MmprojUrl}\"}}");
            Settings.Load(baseDir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.Equal(131072, Settings.Current.LocalAiContextSize);
            Assert.Equal(LocalAiManager.DefaultLlamaCppCudaUrl, Settings.Current.LocalAiLlamaCppUrl);
            Assert.Equal(LocalAiManager.DefaultCudaRuntimeUrl, Settings.Current.LocalAiCudaRuntimeUrl);
            Assert.Equal(LocalAiManager.FastModelProfileId, Settings.Current.LocalAiModelProfile);
            Assert.Equal(LocalAiManager.DefaultModelUrl, Settings.Current.LocalAiModelUrl);
            Assert.Equal(LocalAiManager.DefaultMmprojUrl, Settings.Current.LocalAiMmprojUrl);
            Assert.Equal(LocalAiManager.DefaultMtpUrl, Settings.Current.LocalAiMtpUrl);

            // 5. Schema v9 settings with old Huihui Qwen4 Q8_0 also auto-migrate to DealignAI Qwen4 Q6_K on Load()
            File.WriteAllText(
                Path.Combine(baseDir, "settings.json"),
                $"{{\"settingsSchemaVersion\":9,\"localAiContextSize\":65536,\"localAiModelProfile\":\"fast-qwen4-35b\",\"localAiModelUrl\":\"{LocalAiManager.LegacyHuihuiQwen4Url}\",\"localAiMmprojUrl\":\"{LocalAiManager.LegacyHuihuiQwen4MmprojUrl}\"}}");
            Settings.Load(baseDir);
            Assert.Equal(10, Settings.Current.SettingsSchemaVersion);
            Assert.Equal(131072, Settings.Current.LocalAiContextSize);
            Assert.Equal(LocalAiManager.DefaultModelUrl, Settings.Current.LocalAiModelUrl);
            Assert.Equal(LocalAiManager.DefaultMmprojUrl, Settings.Current.LocalAiMmprojUrl);
            Assert.Equal(LocalAiManager.DefaultMtpUrl, Settings.Current.LocalAiMtpUrl);
        }

        [Fact]
        public void LocalAiMcpServer_HtmlExtractionAndDuckDuckGoParser_ExtractCleanResults()
        {
            string ddgHtml = @"
                <html><body>
                  <div class=""result"">
                    <a class=""result__a"" href=""//duckduckgo.com/l/?uddg=https%3A%2F%2Fexample.com%2Fdocs&amp;rut=abc"">Example <b>Docs</b></a>
                    <a class=""result__snippet"">Fast &amp; clean guide for local LLMs.</a>
                  </div>
                </body></html>";

            List<(string Title, string Url, string Snippet)> results = LocalAiMcpServer.ParseDuckDuckGoHtmlResults(ddgHtml, 5);
            Assert.Single(results);
            Assert.Equal("Example Docs", results[0].Title);
            Assert.Equal("https://example.com/docs", results[0].Url);
            Assert.Equal("Fast & clean guide for local LLMs.", results[0].Snippet);

            string pageHtml = @"<html><head><title>RTX 5080 Specs</title><style>body{color:red}</style></head>
                <body><script>alert('ignore')</script><h1>RTX 5080</h1><p>48 GB VRAM &amp; Blackwell.</p></body></html>";
            string readable = LocalAiMcpServer.ExtractReadableTextFromHtml(pageHtml);
            Assert.Contains("Title: RTX 5080 Specs", readable);
            Assert.Contains("RTX 5080", readable);
            Assert.Contains("48 GB VRAM & Blackwell.", readable);
            Assert.DoesNotContain("alert('ignore')", readable);
            Assert.DoesNotContain("color:red", readable);
        }

        [Fact]
        public async Task LocalAiMcpServer_EndToEndProtocol_VisualFallback_ConfirmationModes_AndEmergencyStop()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_McpE2E");
            Directory.CreateDirectory(baseDir);

            int mcpPort = GetFreeLoopbackPortForTest();
            var cfgSettings = new Settings
            {
                LocalAiPort = 8080,
                LocalAiMcpPort = mcpPort,
                LocalAiPcToolsEnabled = true,
                LocalAiDesktopControlEnabled = true,
                LocalAiDesktopControlFullAuto = false, // Confirm sensitive actions (default)
                LocalAiSystemPrompt = "Unrestricted test assistant."
            };
            Settings.Load(baseDir);
            Settings.Current.LocalAiPort = cfgSettings.LocalAiPort;
            Settings.Current.LocalAiMcpPort = mcpPort;
            Settings.Current.LocalAiPcToolsEnabled = true;
            Settings.Current.LocalAiDesktopControlEnabled = true;
            Settings.Current.LocalAiDesktopControlFullAuto = false;
            Settings.Save();
            LocalAiManager.SaveConfig(baseDir, Settings.Current);

            DesktopAutomationEngine.ResetEmergencyStop();
            var promptedTools = new List<string>();
            ActionConfirmationOutcome nextDecision = ActionConfirmationOutcome.Denied;

            DesktopAutomationEngine.ConfirmationHandlerOverride = p =>
            {
                promptedTools.Add(p.ToolName);
                return nextDecision;
            };
            DesktopAutomationEngine.OcrHandlerOverride = (dir, bounds, ct) => Task.FromResult(new OcrCaptureResult
            {
                Available = true,
                CaptureBounds = bounds,
                Blocks = new List<OcrTextBlock>
                {
                    new OcrTextBlock { Text = "Install Now", Bounds = new ScreenBounds { X = 400, Y = 300, Width = 120, Height = 36 } }
                }
            });
            DesktopAutomationEngine.VisionHandlerOverride = (dir, bounds, prompt, ct) => Task.FromResult(new VisionInspectResult
            {
                Available = true,
                Model = "Qwen2.5-VL-3B-Mock",
                CaptureBounds = bounds,
                Summary = "Custom launcher window with Play icon",
                Elements = new List<VisionElement>
                {
                    new VisionElement { Label = "Play Icon", Type = "icon", X = 512, Y = 384 }
                }
            });

            var fakeWeb = new FakeWebSearchHandler();

            try
            {
                using (var webHttp = new HttpClient(fakeWeb))
                using (var mcp = new LocalAiMcpServer(
                    baseDir,
                    mcpPort,
                    webHttpClient: webHttp,
                    searchEndpointTemplate: "https://mock-search.local/html/?q={0}"))
                {
                    mcp.Start();

                    using (var client = new HttpClient())
                    {
                        // 1. MCP Streamable HTTP initialize
                        string initJson = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = 1,
                            ["method"] = "initialize",
                            ["params"] = new Dictionary<string, object> { ["protocolVersion"] = "2024-11-05" }
                        });
                        using (HttpResponseMessage initResp = await client.PostAsync(mcp.EndpointUrl, new StringContent(initJson, Encoding.UTF8, "application/json")))
                        {
                            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);
                            Assert.True(initResp.Headers.Contains("Mcp-Session-Id"));
                            string body = await initResp.Content.ReadAsStringAsync();
                            Assert.Contains("gfn-unchained-desktop-mcp", body);
                        }

                        // 2. tools/list exposes web, PC, and desktop control tools
                        string listReq = MiniJson.Serialize(new Dictionary<string, object>
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = 2,
                            ["method"] = "tools/list",
                            ["params"] = new Dictionary<string, object>()
                        });
                        using (HttpResponseMessage listResp = await client.PostAsync(mcp.EndpointUrl, new StringContent(listReq, Encoding.UTF8, "application/json")))
                        {
                            string listBody = await listResp.Content.ReadAsStringAsync();
                            Assert.Contains("web_search", listBody);
                            Assert.Contains("run_command", listBody);
                            Assert.Contains("get_ui_tree", listBody);
                            Assert.Contains("screen_ocr", listBody);
                            Assert.Contains("vision_inspect", listBody);
                            Assert.Contains("click", listBody);
                            Assert.Contains("press_keys", listBody);
                        }

                        // 3. get_ui_tree on empty/custom-rendered window auto-triggers Tier 1 OCR + Tier 2 Vision fallback
                        McpToolCallResult treeRes = await mcp.ExecuteToolAsync(
                            "get_ui_tree",
                            new Dictionary<string, object>(),
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: false,
                            CancellationToken.None);
                        Assert.False(treeRes.IsError);
                        Assert.Contains("\"visualFallbackTriggered\":true", treeRes.Text);
                        Assert.Contains("Install Now", treeRes.Text);
                        Assert.Contains("Play Icon", treeRes.Text);

                        // 4. Sensitive action in "Confirm sensitive actions" mode prompts & denies when user clicks Deny
                        McpToolCallResult deniedClick = await mcp.ExecuteToolAsync(
                            "click",
                            new Dictionary<string, object> { ["x"] = 460, ["y"] = 318 },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: false,
                            CancellationToken.None);
                        Assert.True(deniedClick.IsError);
                        Assert.Contains("denied", deniedClick.Text, StringComparison.OrdinalIgnoreCase);
                        Assert.Contains("click", promptedTools);

                        // 5. Sensitive action succeeds when allowed; Full Auto runs without prompting
                        nextDecision = ActionConfirmationOutcome.Allowed;
                        string outFile = Path.Combine(baseDir, "mcp-written.txt");
                        McpToolCallResult allowedWrite = await mcp.ExecuteToolAsync(
                            "write_file",
                            new Dictionary<string, object> { ["path"] = outFile, ["content"] = "MCP OK" },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: false,
                            CancellationToken.None);
                        Assert.False(allowedWrite.IsError);
                        Assert.Equal("MCP OK", File.ReadAllText(outFile));

                        int promptsBeforeFullAuto = promptedTools.Count;
                        McpToolCallResult fullAutoCmd = await mcp.ExecuteToolAsync(
                            "run_command",
                            new Dictionary<string, object> { ["command"] = "echo GFN_MCP_FULL_AUTO" },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: true,
                            CancellationToken.None);
                        Assert.False(fullAutoCmd.IsError);
                        Assert.Contains("GFN_MCP_FULL_AUTO", fullAutoCmd.Text);
                        Assert.Equal(promptsBeforeFullAuto, promptedTools.Count);

                        // 6. Global Emergency Stop (Ctrl+Alt+Esc) immediately disables Full Auto on disk and halts GUI automation
                        Settings.Current.LocalAiDesktopControlFullAuto = true;
                        Settings.Save();
                        LocalAiManager.SaveConfig(baseDir, Settings.Current);

                        DesktopAutomationEngine.TriggerEmergencyStop(baseDir);
                        Assert.True(DesktopAutomationEngine.IsEmergencyStopActive);
                        Assert.False(Settings.Current.LocalAiDesktopControlFullAuto);
                        Assert.False(LocalAiManager.LoadConfig(baseDir).DesktopControlFullAuto);

                        McpToolCallResult blockedByStop = await mcp.ExecuteToolAsync(
                            "click",
                            new Dictionary<string, object> { ["x"] = 100, ["y"] = 100 },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: true,
                            CancellationToken.None);
                        Assert.True(blockedByStop.IsError);
                        Assert.Contains("Emergency Stop", blockedByStop.Text, StringComparison.OrdinalIgnoreCase);

                        // 7. Web search & fetch via MCP
                        McpToolCallResult searchRes = await mcp.ExecuteToolAsync(
                            "web_search",
                            new Dictionary<string, object> { ["query"] = "RTX 5080" },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: false,
                            CancellationToken.None);
                        Assert.False(searchRes.IsError);
                        Assert.Contains("GPU Spec", searchRes.Text);

                        // 8. list_installed_apps & launch_app resolve portable Waterfox + URL cleanly
                        string fakeWf = Path.Combine(baseDir, "PortableApps", "Waterfox", "waterfox.exe");
                        Directory.CreateDirectory(Path.GetDirectoryName(fakeWf));
                        File.WriteAllText(fakeWf, "wf");

                        DesktopAutomationEngine.ResetEmergencyStop();
                        McpToolCallResult appsRes = await mcp.ExecuteToolAsync(
                            "list_installed_apps",
                            new Dictionary<string, object>(),
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: false,
                            CancellationToken.None);
                        Assert.False(appsRes.IsError);
                        Assert.Contains("Waterfox", appsRes.Text);

                        McpToolCallResult launchRes = await mcp.ExecuteToolAsync(
                            "launch_app",
                            new Dictionary<string, object> { ["app"] = "waterfox", ["url"] = "https://www.nexusmods.com/liesofp" },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: true,
                            CancellationToken.None);
                        Assert.False(launchRes.IsError);
                        Assert.Contains("waterfox.exe", launchRes.Text);
                        Assert.Contains("nexusmods.com/liesofp", launchRes.Text);

                        // 9. download_file saves binary payload directly to disk and returns verified byte count
                        string dlDest = Path.Combine(baseDir, "Downloads", "test-mod.zip");
                        McpToolCallResult dlRes = await mcp.ExecuteToolAsync(
                            "download_file",
                            new Dictionary<string, object> { ["url"] = "https://mock-web.local/mod.zip", ["destination_path"] = dlDest },
                            pcToolsEnabled: true,
                            desktopControlEnabled: true,
                            fullAutoEnabled: true,
                            CancellationToken.None);
                        Assert.False(dlRes.IsError);
                        Assert.True(File.Exists(dlDest));
                        Assert.Contains("\"bytes\":", dlRes.Text);
                    }
                }
            }
            finally
            {
                DesktopAutomationEngine.ConfirmationHandlerOverride = null;
                DesktopAutomationEngine.OcrHandlerOverride = null;
                DesktopAutomationEngine.VisionHandlerOverride = null;
                DesktopAutomationEngine.ResetEmergencyStop();
            }
        }

        [Fact]
        public void VmContextManager_SyncsCompactNoBomAntigravityContext_PreservesUserNotes_AndResolvesPortableApps()
        {
            string baseDir = Path.Combine(_tempRoot, "GFNUnchained_VmContext");
            string wfExe = Path.Combine(baseDir, "PortableApps", "Waterfox", "waterfox.exe");
            string npExe = Path.Combine(baseDir, "PortableApps", "Notepad++", "notepad++.exe");
            string pwshExe = Path.Combine(baseDir, "SilentApps", "Powershell", "pwsh.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(wfExe));
            Directory.CreateDirectory(Path.GetDirectoryName(npExe));
            Directory.CreateDirectory(Path.GetDirectoryName(pwshExe));
            File.WriteAllText(wfExe, "wf");
            File.WriteAllText(npExe, "np");
            File.WriteAllText(pwshExe, "pwsh");

            // Pre-seed custom user instruction in GEMINI.md to ensure sync preserves it
            string geminiMd = VmContextManager.GetGeminiMdPath(baseDir);
            Directory.CreateDirectory(Path.GetDirectoryName(geminiMd));
            File.WriteAllText(geminiMd, "# My Personal Notes\nAlways answer concisely.\n", new UTF8Encoding(false));

            var settings = new Settings { LocalAiPort = 8080, LocalAiMcpPort = 8095 };
            VmContextManager.SyncAntigravityContext(baseDir, settings);

            // Verify GEMINI.md is UTF-8 without BOM, preserves user notes, stays compact, and includes VM + project + app paths
            byte[] mdBytes = File.ReadAllBytes(geminiMd);
            Assert.False(mdBytes.Length >= 3 && mdBytes[0] == 0xEF && mdBytes[1] == 0xBB && mdBytes[2] == 0xBF, "GEMINI.md must not have UTF-8 BOM");
            string mdText = Encoding.UTF8.GetString(mdBytes);
            Assert.Contains("My Personal Notes", mdText);
            Assert.Contains(VmContextManager.RepoUrl, mdText);
            Assert.Contains("GeForce NOW", mdText);
            Assert.Contains("Waterfox", mdText);
            Assert.Contains("Notepad++", mdText);
            Assert.True(mdText.Length < 2500, $"Antigravity context should stay compact (actual {mdText.Length} chars)");

            // Verify second sync updates in-place without duplicating managed block
            VmContextManager.SyncAntigravityContext(baseDir, settings);
            string mdAfterSecondSync = File.ReadAllText(geminiMd);
            Assert.Equal(1, mdAfterSecondSync.Split(new[] { VmContextManager.ManagedBlockStart }, StringSplitOptions.None).Length - 1);

            // Verify global always_on rule file exists without BOM
            string rulePath = VmContextManager.GetAntigravityGlobalRulePath(baseDir);
            Assert.True(File.Exists(rulePath));
            byte[] ruleBytes = File.ReadAllBytes(rulePath);
            Assert.True(ruleBytes[0] == (byte)'-', "Global rule must start cleanly with YAML frontmatter (no BOM)");
            string ruleText = Encoding.UTF8.GetString(ruleBytes);
            Assert.Contains("trigger: always_on", ruleText);
            Assert.Contains(VmContextManager.RepoUrl, ruleText);

            // Verify app resolver aliases
            Assert.Equal(wfExe, VmContextManager.ResolveAppExecutable(baseDir, "browser"));
            Assert.Equal(wfExe, VmContextManager.ResolveAppExecutable(baseDir, "waterfox"));
            Assert.Equal(npExe, VmContextManager.ResolveAppExecutable(baseDir, "notepad++"));
            Assert.Equal(pwshExe, VmContextManager.ResolveAppExecutable(baseDir, "pwsh"));

            // Verify Local AI compact context block
            string localBlock = VmContextManager.BuildLocalAiContextBlock(baseDir, settings);
            Assert.Contains(VmContextManager.LocalAiContextHeader, localBlock);
            Assert.Contains("launch_app", localBlock);
            Assert.Contains("Waterfox", localBlock);
            Assert.True(localBlock.Length < 1800, $"Local AI context should stay compact (actual {localBlock.Length} chars)");
        }

        private static int GetFreeLoopbackPortForTest()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            try { return ((IPEndPoint)tcp.LocalEndpoint).Port; }
            finally { tcp.Stop(); }
        }

        private sealed class FakeWebSearchHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string host = request.RequestUri.Host;
                if (host == "mock-search.local")
                {
                    string ddg = "<html><body><a class=\"result__a\" href=\"https://mock-web.local/spec\">GPU Spec</a><a class=\"result__snippet\">Blackwell 48GB info</a></body></html>";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ddg, Encoding.UTF8, "text/html") });
                }

                if (host == "mock-web.local")
                {
                    if (request.RequestUri.AbsolutePath == "/mod.zip")
                    {
                        byte[] zipBytes = Encoding.UTF8.GetBytes("PK-MOCK-MOD-ARCHIVE");
                        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                        resp.Content.Headers.ContentLength = zipBytes.Length;
                        return Task.FromResult(resp);
                    }
                    string page = "<html><head><title>GPU Spec</title></head><body><p>RTX 5080 Blackwell 48GB VRAM verified.</p></body></html>";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/html") });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }

        private sealed class RangeAndHealthHandler : HttpMessageHandler
        {
            private readonly byte[] _payload;
            public long? RequestedRangeFrom { get; private set; }

            public RangeAndHealthHandler(byte[] payload) => _payload = payload;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri.AbsolutePath == "/health")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("{\"error\":{\"code\":503,\"message\":\"Loading model\"}}", Encoding.UTF8, "application/json")
                    });
                }

                long start = request.Headers.Range?.Ranges?.FirstOrDefault()?.From ?? 0;
                RequestedRangeFrom = request.Headers.Range?.Ranges?.FirstOrDefault()?.From;
                byte[] slice = _payload.Skip((int)start).ToArray();
                var resp = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(slice)
                };
                resp.Content.Headers.ContentLength = slice.Length;
                return Task.FromResult(resp);
            }
        }

        private sealed class FakeGoogleDriveHandler : HttpMessageHandler
        {
            private readonly Dictionary<string, FakeDriveRecord> _items = new Dictionary<string, FakeDriveRecord>();
            private int _nextId = 1;
            public int TokenRefreshCount { get; private set; }
            public int PatchCount { get; private set; }
            public int DeleteCount { get; private set; }

            private sealed class FakeDriveRecord
            {
                public string Id;
                public string Name;
                public string MimeType;
                public string ParentId;
                public byte[] Data;
                public DateTime ModifiedUtc;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri.AbsolutePath;
                string query = Uri.UnescapeDataString(request.RequestUri.Query ?? string.Empty);

                if (path == "/token")
                {
                    TokenRefreshCount++;
                    string json = $"{{\"access_token\":\"fresh-access-token-{TokenRefreshCount}\",\"expires_in\":3600}}";
                    return JsonResponse(HttpStatusCode.OK, json);
                }

                // Download media
                if (request.Method == HttpMethod.Get && query.Contains("alt=media") && path.StartsWith("/drive/v3/files/"))
                {
                    string id = path.Substring("/drive/v3/files/".Length);
                    if (_items.TryGetValue(id, out FakeDriveRecord rec))
                    {
                        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(rec.Data ?? Array.Empty<byte>()) };
                        return resp;
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                // List files / folders
                if (request.Method == HttpMethod.Get && path == "/drive/v3/files")
                {
                    string q = ExtractQueryParam(request.RequestUri.Query, "q");
                    IEnumerable<FakeDriveRecord> matches = _items.Values;

                    if (q.Contains($"mimeType='{GoogleDriveClient.FolderMimeType}'"))
                        matches = matches.Where(x => x.MimeType == GoogleDriveClient.FolderMimeType);
                    else if (q.Contains($"mimeType!='{GoogleDriveClient.FolderMimeType}'"))
                        matches = matches.Where(x => x.MimeType != GoogleDriveClient.FolderMimeType);

                    var nameMatch = System.Text.RegularExpressions.Regex.Match(q, @"name='([^']+)'");
                    if (nameMatch.Success)
                        matches = matches.Where(x => string.Equals(x.Name, nameMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase));

                    var parentMatch = System.Text.RegularExpressions.Regex.Match(q, @"'([^']+)' in parents");
                    if (parentMatch.Success)
                        matches = matches.Where(x => string.Equals(x.ParentId, parentMatch.Groups[1].Value, StringComparison.Ordinal));

                    var list = new DriveFileListResponse
                    {
                        Files = matches.OrderByDescending(x => x.ModifiedUtc).Select(x => new DriveFileItem
                        {
                            Id = x.Id,
                            Name = x.Name,
                            MimeType = x.MimeType,
                            ModifiedTime = x.ModifiedUtc.ToString("O"),
                            Size = (x.Data?.Length ?? 0).ToString()
                        }).ToList()
                    };
                    return JsonResponse(HttpStatusCode.OK, Serialize(list));
                }

                // Create folder
                if (request.Method == HttpMethod.Post && path == "/drive/v3/files")
                {
                    string body = await request.Content.ReadAsStringAsync();
                    DriveCreateMetadata meta = Deserialize<DriveCreateMetadata>(body);
                    string id = "f" + (_nextId++);
                    _items[id] = new FakeDriveRecord
                    {
                        Id = id,
                        Name = meta.Name,
                        MimeType = meta.MimeType ?? GoogleDriveClient.FolderMimeType,
                        ParentId = meta.Parents?.FirstOrDefault(),
                        ModifiedUtc = DateTime.UtcNow
                    };
                    return JsonResponse(HttpStatusCode.OK, Serialize(new DriveFileItem { Id = id, Name = meta.Name }));
                }

                // Multipart upload (POST create or PATCH update)
                if (path.StartsWith("/upload/drive/v3/files"))
                {
                    byte[] raw = await request.Content.ReadAsByteArrayAsync();
                    (string metaJson, byte[] zipBytes) = ParseMultipartRelated(raw, request.Content.Headers.ContentType.ToString());
                    DriveCreateMetadata meta = Deserialize<DriveCreateMetadata>(metaJson);

                    if (request.Method.Method == "PATCH")
                    {
                        PatchCount++;
                        string id = path.Substring("/upload/drive/v3/files/".Length);
                        if (_items.TryGetValue(id, out FakeDriveRecord existing))
                        {
                            existing.Data = zipBytes;
                            existing.ModifiedUtc = DateTime.UtcNow;
                            return JsonResponse(HttpStatusCode.OK, Serialize(new DriveFileItem { Id = id, Name = existing.Name }));
                        }
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    else
                    {
                        string id = "z" + (_nextId++);
                        _items[id] = new FakeDriveRecord
                        {
                            Id = id,
                            Name = meta.Name,
                            MimeType = "application/zip",
                            ParentId = meta.Parents?.FirstOrDefault(),
                            Data = zipBytes,
                            ModifiedUtc = DateTime.UtcNow
                        };
                        return JsonResponse(HttpStatusCode.OK, Serialize(new DriveFileItem { Id = id, Name = meta.Name }));
                    }
                }

                // Delete file
                if (request.Method == HttpMethod.Delete && path.StartsWith("/drive/v3/files/"))
                {
                    DeleteCount++;
                    string id = path.Substring("/drive/v3/files/".Length);
                    _items.Remove(id);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            private static (string MetaJson, byte[] Binary) ParseMultipartRelated(byte[] payload, string contentType)
            {
                string boundary = contentType.Split(new[] { "boundary=" }, StringSplitOptions.None)[1].Trim();
                byte[] delim = Encoding.ASCII.GetBytes("--" + boundary);
                byte[] crlf2 = Encoding.ASCII.GetBytes("\r\n\r\n");

                int p1 = IndexOf(payload, delim, 0) + delim.Length;
                int metaStart = IndexOf(payload, crlf2, p1) + crlf2.Length;
                int p2 = IndexOf(payload, delim, metaStart);
                string metaJson = Encoding.UTF8.GetString(payload, metaStart, p2 - metaStart - 2);

                int binStart = IndexOf(payload, crlf2, p2) + crlf2.Length;
                int p3 = IndexOf(payload, delim, binStart);
                int binLen = p3 - binStart - 2;
                byte[] bin = new byte[binLen];
                Buffer.BlockCopy(payload, binStart, bin, 0, binLen);
                return (metaJson, bin);
            }

            private static int IndexOf(byte[] haystack, byte[] needle, int start)
            {
                for (int i = start; i <= haystack.Length - needle.Length; i++)
                {
                    bool ok = true;
                    for (int j = 0; j < needle.Length; j++)
                    {
                        if (haystack[i + j] != needle[j]) { ok = false; break; }
                    }
                    if (ok) return i;
                }
                return -1;
            }

            private static string ExtractQueryParam(string rawQuery, string key)
            {
                foreach (string part in rawQuery.TrimStart('?').Split('&'))
                {
                    int eq = part.IndexOf('=');
                    if (eq > 0 && part.Substring(0, eq) == key)
                        return Uri.UnescapeDataString(part.Substring(eq + 1));
                }
                return string.Empty;
            }

            private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
                new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

            private static string Serialize<T>(T obj)
            {
                using (var ms = new MemoryStream())
                {
                    new DataContractJsonSerializer(typeof(T)).WriteObject(ms, obj);
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }

            private static T Deserialize<T>(string json)
            {
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                {
                    return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
                }
            }
        }

        [Fact]
        public async Task WinRustPayloadExtractor_And_AppInstaller_ExtractOnlyNonAdminPortableApps()
        {
            byte[] MakeDummyPe(string marker)
            {
                var buf = new byte[256];
                buf[0] = (byte)'M';
                buf[1] = (byte)'Z';
                BitConverter.GetBytes(0x80).CopyTo(buf, 0x3C);
                buf[0x80] = (byte)'P';
                buf[0x81] = (byte)'E';
                byte[] tag = Encoding.ASCII.GetBytes(marker);
                Array.Copy(tag, 0, buf, 0xA0, Math.Min(tag.Length, 64));
                return buf;
            }

            var embedded = new (string Name, byte[] Data)[]
            {
                ("rust-explorer.exe", MakeDummyPe("WINRUST-EXPLORER")),
                ("topbar.exe", MakeDummyPe("WINRUST-TOPBAR")),
                ("wiztree.exe", MakeDummyPe("WINRUST-DISK")),
                ("photoview.exe", MakeDummyPe("WINRUST-PHOTO")),
                ("Task manager.exe", MakeDummyPe("WINRUST-TASKMGR")),
                ("wintools.exe", MakeDummyPe("WINRUST-TOOLS")),
                ("debloat.exe", MakeDummyPe("ADMIN-DEBLOAT")),
                ("purge.exe", MakeDummyPe("ADMIN-PURGE"))
            };

            byte[] syntheticInstaller = CreateSyntheticWinRustPe(embedded);
            var discovered = WinRustPayloadExtractor.FindEmbeddedPayloads(syntheticInstaller);
            Assert.Equal(embedded.Length, discovered.Count);

            string tempRoot = Path.Combine(Path.GetTempPath(), "OpenGFN_WinRustTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                string appsRoot = Path.Combine(tempRoot, "PortableApps");
                var routes = new Dictionary<string, byte[]>
                {
                    ["/WinRust.exe"] = syntheticInstaller
                };

                using (var server = new MiniHttpServer(routes))
                {
                    string manifestJson = $@"[
                      {{
                        ""name"": ""WinRust"",
                        ""fileExtension"": ""winrust"",
                        ""exeName"": ""rust-explorer.exe"",
                        ""run"": ""false"",
                        ""url"": ""{server.BaseUrl}/WinRust.exe"",
                        ""version"": ""0.8.5""
                      }}
                    ]";
                    routes["/apps.json"] = Encoding.UTF8.GetBytes(manifestJson);

                    await AppInstaller.InstallAllAsync(appsRoot, $"{server.BaseUrl}/apps.json", null, useBuiltInFallback: false);
                    int requestsAfterFirstRun = server.RequestCount;

                    string winRustDir = Path.Combine(appsRoot, "WinRust");
                    Assert.True(File.Exists(Path.Combine(winRustDir, "rust-explorer.exe")));
                    Assert.True(File.Exists(Path.Combine(winRustDir, "topbar.exe")));
                    Assert.True(File.Exists(Path.Combine(winRustDir, "wiztree.exe")));
                    Assert.True(File.Exists(Path.Combine(winRustDir, "photoview.exe")));
                    Assert.True(File.Exists(Path.Combine(winRustDir, "Task manager.exe")));
                    Assert.True(File.Exists(Path.Combine(winRustDir, "wintools.exe")));
                    Assert.False(File.Exists(Path.Combine(winRustDir, "debloat.exe")));
                    Assert.False(File.Exists(Path.Combine(winRustDir, "purge.exe")));
                    Assert.False(File.Exists(winRustDir + ".installer.exe"));
                    Assert.Equal("0.8.5", File.ReadAllText(Path.Combine(winRustDir, ".version")).Trim());
                    Assert.Equal(embedded[0].Data, File.ReadAllBytes(Path.Combine(winRustDir, "rust-explorer.exe")));

                    // Second pass with same version must skip re-downloading WinRust.exe
                    await AppInstaller.InstallAllAsync(appsRoot, $"{server.BaseUrl}/apps.json", null, useBuiltInFallback: false);
                    Assert.Equal(requestsAfterFirstRun + 1, server.RequestCount); // manifest only, no re-download
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        private static byte[] CreateSyntheticWinRustPe((string Name, byte[] Data)[] payloads)
        {
            const ulong imageBase = 0x140000000UL;
            const int peOffset = 0x80;
            const int optOffset = peOffset + 24;
            const int optSize = 0xF0;
            const int secTableOffset = optOffset + optSize;
            const int rdataRawOffset = 0x400;
            const uint rdataVa = 0x1000;

            using (var rdata = new MemoryStream())
            {
                var tableEntries = new List<(ulong NameVa, ulong NameLen, ulong DataVa, ulong DataLen)>();
                foreach ((string name, byte[] data) in payloads)
                {
                    byte[] nameBytes = Encoding.ASCII.GetBytes(name);
                    ulong nameVa = imageBase + rdataVa + (ulong)rdata.Position;
                    rdata.Write(nameBytes, 0, nameBytes.Length);
                    while ((rdata.Position & 7) != 0) rdata.WriteByte(0);

                    ulong dataVa = imageBase + rdataVa + (ulong)rdata.Position;
                    rdata.Write(data, 0, data.Length);
                    while ((rdata.Position & 7) != 0) rdata.WriteByte(0);

                    tableEntries.Add((nameVa, (ulong)nameBytes.Length, dataVa, (ulong)data.Length));
                }

                foreach (var entry in tableEntries)
                {
                    rdata.Write(BitConverter.GetBytes(entry.NameVa), 0, 8);
                    rdata.Write(BitConverter.GetBytes(entry.NameLen), 0, 8);
                    rdata.Write(BitConverter.GetBytes(entry.DataVa), 0, 8);
                    rdata.Write(BitConverter.GetBytes(entry.DataLen), 0, 8);
                }

                byte[] rdataBytes = rdata.ToArray();
                byte[] pe = new byte[rdataRawOffset + rdataBytes.Length];
                pe[0] = (byte)'M';
                pe[1] = (byte)'Z';
                BitConverter.GetBytes(peOffset).CopyTo(pe, 0x3C);

                pe[peOffset] = (byte)'P';
                pe[peOffset + 1] = (byte)'E';
                BitConverter.GetBytes((ushort)1).CopyTo(pe, peOffset + 6); // 1 section
                BitConverter.GetBytes((ushort)optSize).CopyTo(pe, peOffset + 20);
                BitConverter.GetBytes((ushort)0x20B).CopyTo(pe, optOffset); // PE32+
                BitConverter.GetBytes(imageBase).CopyTo(pe, optOffset + 24);

                Encoding.ASCII.GetBytes(".rdata").CopyTo(pe, secTableOffset);
                BitConverter.GetBytes((uint)rdataBytes.Length).CopyTo(pe, secTableOffset + 8);
                BitConverter.GetBytes(rdataVa).CopyTo(pe, secTableOffset + 12);
                BitConverter.GetBytes((uint)rdataBytes.Length).CopyTo(pe, secTableOffset + 16);
                BitConverter.GetBytes((uint)rdataRawOffset).CopyTo(pe, secTableOffset + 20);

                Array.Copy(rdataBytes, 0, pe, rdataRawOffset, rdataBytes.Length);
                return pe;
            }
        }

        [Fact]
        public async Task SilentAppInstaller_InstallsAndConfiguresAria2_FlattensZip_CreatesShimAndConfig_AndAddsToPath()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "OpenGFN_Aria2Test_" + Guid.NewGuid().ToString("N"));
            string fakeHome = Path.Combine(tempRoot, "UserHome");
            string prevPath = Environment.GetEnvironmentVariable("PATH");
            string prevAria2Root = Environment.GetEnvironmentVariable("ARIA2_ROOT");
            try
            {
                string baseDir = Path.Combine(tempRoot, "GFNUnchained");
                Directory.CreateDirectory(baseDir);
                Directory.CreateDirectory(fakeHome);

                // Mimic official release archive layout: aria2-1.37.0-win-64bit-build1/aria2c.exe
                byte[] nestedZip = CreateZipWithFile("aria2-1.37.0-win-64bit-build1/aria2c.exe", "fake-aria2c-binary");
                var routes = new Dictionary<string, byte[]>
                {
                    ["/aria2.zip"] = nestedZip
                };

                using (var server = new MiniHttpServer(routes))
                {
                    string manifestJson = $@"[
                      {{
                        ""name"": ""Aria2"",
                        ""fileExtension"": ""exe"",
                        ""fileName"": ""aria2c"",
                        ""archive"": ""true"",
                        ""run"": ""false"",
                        ""url"": ""{server.BaseUrl}/aria2.zip"",
                        ""version"": ""1.37.0""
                      }}
                    ]";
                    routes["/silent-apps.json"] = Encoding.UTF8.GetBytes(manifestJson);

                    await SilentAppInstaller.InstallAndConfigureAsync(baseDir, $"{server.BaseUrl}/silent-apps.json");
                    SilentAppInstaller.ConfigureAria2(baseDir, fakeHome);

                    string aria2Dir = Path.Combine(baseDir, "SilentApps", "Aria2");
                    string aria2Exe = Path.Combine(aria2Dir, "aria2c.exe");
                    string aria2Shim = Path.Combine(aria2Dir, "aria2.cmd");
                    string nestedDir = Path.Combine(aria2Dir, "aria2-1.37.0-win-64bit-build1");

                    Assert.True(File.Exists(aria2Exe));
                    Assert.Equal("fake-aria2c-binary", File.ReadAllText(aria2Exe));
                    Assert.False(Directory.Exists(nestedDir));
                    Assert.True(File.Exists(aria2Shim));
                    Assert.Contains("aria2c.exe", File.ReadAllText(aria2Shim));

                    Assert.Equal(aria2Dir, Environment.GetEnvironmentVariable("ARIA2_ROOT"));
                    Assert.Contains(aria2Dir, Environment.GetEnvironmentVariable("PATH") ?? string.Empty);

                    string persistentConf = Path.Combine(baseDir, "aria2.conf");
                    string userConf = Path.Combine(fakeHome, ".aria2", "aria2.conf");
                    Assert.True(File.Exists(persistentConf));
                    Assert.True(File.Exists(userConf));
                    string confText = File.ReadAllText(userConf);
                    Assert.Contains("max-connection-per-server=16", confText);
                    Assert.Contains("file-allocation=none", confText);

                    // User customizations in I:\Apps\GFNUnchained\aria2.conf are preserved and re-synced
                    File.AppendAllText(persistentConf, "max-overall-download-limit=50M\n");
                    SilentAppInstaller.ConfigureAria2(baseDir, fakeHome);
                    Assert.Contains("max-overall-download-limit=50M", File.ReadAllText(userConf));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", prevPath);
                Environment.SetEnvironmentVariable("ARIA2_ROOT", prevAria2Root);
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        private static byte[] CreateZipWithFile(string entryName, string content)
        {
            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    ZipArchiveEntry entry = archive.CreateEntry(entryName);
                    using (var writer = new StreamWriter(entry.Open(), Encoding.UTF8))
                    {
                        writer.Write(content);
                    }
                }
                return ms.ToArray();
            }
        }

        private sealed class MiniHttpServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly Dictionary<string, byte[]> _routes;
            private int _requestCount;

            public MiniHttpServer(Dictionary<string, byte[]> routes)
            {
                _routes = routes;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                BaseUrl = $"http://127.0.0.1:{port}";
                _ = Task.Run(AcceptLoopAsync);
            }

            public string BaseUrl { get; }
            public int RequestCount => Volatile.Read(ref _requestCount);

            private async Task AcceptLoopAsync()
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        using (client)
                        using (NetworkStream stream = client.GetStream())
                        using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true))
                        {
                            string requestLine = await reader.ReadLineAsync();
                            if (string.IsNullOrEmpty(requestLine))
                                return;

                            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }

                            Interlocked.Increment(ref _requestCount);
                            string[] parts = requestLine.Split(' ');
                            string path = parts.Length > 1 ? parts[1] : "/";

                            if (_routes.TryGetValue(path, out byte[] body))
                            {
                                string header =
                                    $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                                byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                                await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
                                await stream.WriteAsync(body, 0, body.Length);
                            }
                            else
                            {
                                byte[] notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(notFound, 0, notFound.Length);
                            }
                        }
                    });
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                _cts.Dispose();
            }
        }
    }
}
