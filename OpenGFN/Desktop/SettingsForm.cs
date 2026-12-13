using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows.Forms;
using OpenGFN.Core;
using OpenGFN.Installers;
using OpenGFN.Persistence;
using OpenGFN.Steam;

namespace OpenGFN.Desktop
{
    /// <summary>
    /// GFN Unchained Control Hub — custom sidebar-driven dashboard with live storage/system telemetry,
    /// quick actions, engine toggles, wallpaper studio, startup script runner, and custom app installer.
    /// </summary>
    internal sealed class SettingsForm : Form
    {
        private static readonly Color BgDark = Color.FromArgb(13, 17, 23);
        private static readonly Color SidebarBg = Color.FromArgb(18, 24, 33);
        private static readonly Color CardBg = Color.FromArgb(24, 32, 44);
        private static readonly Color InputBg = Color.FromArgb(16, 22, 30);
        private static readonly Color Emerald = Color.FromArgb(16, 185, 129);
        private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

        private readonly string _baseDirectory;
        private readonly Panel[] _pages;
        private readonly Button[] _navButtons;

        private CheckBox _chkSteam64;
        private CheckBox _chkSteamInput;
        private CheckBox _chkHotkeys;
        private CheckBox _chkDotNet;
        private CheckBox _chkNvapi;
        private CheckBox _chkAutoHide;
        private CheckBox _chkJumpIntoAction;
        private TextBox _txtJumpTarget;
        private RadioButton _rbSignatureWall;
        private RadioButton _rbBingWall;
        private RadioButton _rbCustomWall;
        private TextBox _txtWallpaperPath;
        private CheckBox _chkStartupBatch;
        private TextBox _txtBatchContent;

        private TextBox _txtCustomAppName;
        private TextBox _txtCustomAppExe;
        private TextBox _txtCustomAppUrl;
        private ComboBox _cmbCustomAppType;

        public SettingsForm(string baseDirectory)
        {
            _baseDirectory = baseDirectory;
            Text = "GFN Unchained Hub";
            Size = new Size(800, 580);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = Color.WhiteSmoke;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            // Top emerald accent stripe
            var topStripe = new Panel
            {
                Dock = DockStyle.Top,
                Height = 3,
                BackColor = Emerald
            };

            // Header bar with telemetry
            var header = BuildHeaderPanel();

            // Left sidebar
            var sidebar = new Panel
            {
                Location = new Point(0, 75),
                Size = new Size(200, 466),
                BackColor = SidebarBg
            };

            // Content host
            var contentHost = new Panel
            {
                Location = new Point(200, 75),
                Size = new Size(584, 410),
                BackColor = BgDark
            };

            _pages = new[]
            {
                BuildOverviewPage(),
                BuildEnginePage(),
                BuildWallpaperPage(),
                BuildStartupAndAppsPage()
            };

            foreach (Panel p in _pages)
            {
                p.Dock = DockStyle.Fill;
                p.Visible = false;
                contentHost.Controls.Add(p);
            }

            string[] navLabels =
            {
                "⚡  Quick Actions",
                "🎮  Engine && Gaming",
                "🎨  Wallpaper Studio",
                "🚀  Startup && Apps"
            };
            _navButtons = new Button[navLabels.Length];
            for (int i = 0; i < navLabels.Length; i++)
            {
                int idx = i;
                var btn = new Button
                {
                    Text = navLabels[i],
                    TextAlign = ContentAlignment.MiddleLeft,
                    Padding = new Padding(14, 0, 0, 0),
                    Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                    Location = new Point(10, 16 + i * 48),
                    Size = new Size(180, 40),
                    FlatStyle = FlatStyle.Flat,
                    ForeColor = Color.WhiteSmoke,
                    BackColor = SidebarBg
                };
                btn.FlatAppearance.BorderSize = 0;
                btn.Click += (s, e) => SelectPage(idx);
                _navButtons[i] = btn;
                sidebar.Controls.Add(btn);
            }

            var lblFooterBrand = new Label
            {
                Text = "GFN UNCHAINED\ngithub.com/Hisokaqq/GFN",
                Font = new Font("Segoe UI", 8f),
                ForeColor = TextMuted,
                Location = new Point(16, 412),
                AutoSize = true
            };
            sidebar.Controls.Add(lblFooterBrand);

            // Bottom Save bar
            var footerBar = new Panel
            {
                Location = new Point(200, 485),
                Size = new Size(584, 56),
                BackColor = SidebarBg
            };

            var btnSave = CreatePrimaryButton("Save Changes", new Point(420, 10), new Size(144, 36));
            btnSave.Click += (s, e) =>
            {
                SaveSettings();
                Close();
            };

            var lblStatus = new Label
            {
                Text = $"Workspace: {_baseDirectory}",
                Font = new Font("Consolas", 8.5f),
                ForeColor = TextMuted,
                Location = new Point(18, 20),
                AutoSize = true
            };

            footerBar.Controls.Add(lblStatus);
            footerBar.Controls.Add(btnSave);

            Controls.AddRange(new Control[] { topStripe, header, sidebar, contentHost, footerBar });
            SelectPage(0);
        }

        private Panel BuildHeaderPanel()
        {
            var header = new Panel
            {
                Location = new Point(0, 3),
                Size = new Size(800, 72),
                BackColor = SidebarBg
            };

            var lblTitle = new Label
            {
                Text = "GFN UNCHAINED",
                Font = new Font("Segoe UI", 16f, FontStyle.Bold),
                ForeColor = Color.White,
                Location = new Point(18, 12),
                AutoSize = true
            };

            var lblSub = new Label
            {
                Text = "Cloud Desktop, Telemetry && Persistence Control Hub  •  by Hisokaqq",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = Emerald,
                Location = new Point(20, 43),
                AutoSize = true
            };

            var lblTelemetry = new Label
            {
                Text = BuildTelemetrySummary(),
                Font = new Font("Consolas", 8.8f),
                ForeColor = TextMuted,
                TextAlign = ContentAlignment.TopRight,
                Location = new Point(440, 16),
                Size = new Size(330, 44)
            };

            header.Controls.AddRange(new Control[] { lblTitle, lblSub, lblTelemetry });
            return header;
        }

        private string BuildTelemetrySummary()
        {
            string driveInfoText = "I:\\ Storage: Ephemeral Mode";
            try
            {
                string root = Path.GetPathRoot(_baseDirectory);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady)
                    {
                        double freeGb = di.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                        double totalGb = di.TotalSize / (1024.0 * 1024 * 1024);
                        driveInfoText = $"Drive {di.Name.TrimEnd('\\')}  {freeGb:F1} GB free / {totalGb:F1} GB";
                    }
                }
            }
            catch { }

            TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount & int.MaxValue);
            return $"{driveInfoText}\nCPU Threads: {Environment.ProcessorCount}  •  Up: {(int)uptime.TotalMinutes}m";
        }

        private Panel BuildOverviewPage()
        {
            var page = new Panel();

            var lblSec1 = CreateSectionLabel("Quick Session Actions", new Point(20, 16));

            var btnFolder = CreateCardButton("📂  Open Unchained Folder", new Point(20, 48), new Size(260, 44));
            btnFolder.Click += (s, e) => OpenDirectoryInPortableExplorer(_baseDirectory);

            var btnPwsh = CreateCardButton("💻  Launch PowerShell 7 (pwsh)", new Point(296, 48), new Size(260, 44));
            btnPwsh.Click += (s, e) => LaunchPowerShell7();

            var btnLog = CreateCardButton("📜  View Session Log", new Point(20, 102), new Size(260, 44));
            btnLog.Click += (s, e) => OpenSessionLog();

            var btnCleanCache = CreateCardButton("🧹  Clean Temp && DXCache", new Point(296, 102), new Size(260, 44));
            btnCleanCache.Click += (s, e) =>
            {
                try
                {
                    GameSavesManager.RemoveDxCacheBloat(Path.Combine(_baseDirectory, "Game Saves"));
                    MessageBox.Show("Cleaned persisted DXCache bloat.", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not clean cache: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            var lblSec2 = CreateSectionLabel("Jump Into Action (Auto-Launch After Boot)", new Point(20, 174));

            _chkJumpIntoAction = new CheckBox
            {
                Text = "Automatically launch a Steam game (AppID / steam://run/<id>) or program (.exe / .lnk):",
                Checked = Settings.Current.JumpIntoActionEnabled,
                Location = new Point(22, 206),
                AutoSize = true
            };

            _txtJumpTarget = CreateTextBox(Settings.Current.JumpIntoActionTarget, new Point(22, 236), 534);

            var lblHint = new Label
            {
                Text = "Tip: Type '730' to auto-launch Counter-Strike 2, or a full path like I:\\MyTools\\App.exe.\n" +
                       "Session Hotkeys:  Ctrl+F4 (Close)  •  Ctrl+L (Show Desktop)  •  Ctrl+Tab (Switch)  •  Ctrl+Win (Start)",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = TextMuted,
                Location = new Point(22, 274),
                Size = new Size(540, 52)
            };

            var btnShutdown = new Button
            {
                Text = "⏻  Shutdown Session (Flush Saves && Exit GFN)",
                Location = new Point(20, 340),
                Size = new Size(536, 44),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(127, 29, 29),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.8f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnShutdown.FlatAppearance.BorderColor = Color.FromArgb(220, 38, 38);
            btnShutdown.FlatAppearance.BorderSize = 1;
            btnShutdown.Click += async (s, e) =>
            {
                DialogResult confirm = MessageBox.Show(
                    "Flush registry & desktop shortcuts and cleanly shut down this GeForce NOW session?",
                    "GFN Unchained — Shutdown Session",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (confirm != DialogResult.Yes)
                    return;

                btnShutdown.Enabled = false;
                btnShutdown.Text = "Flushing saves && ending session...";
                await SessionShutdown.ExecuteAsync(_baseDirectory, Settings.Current.RegistryManifestUrl);
                Close();
            };

            page.Controls.AddRange(new Control[]
            {
                lblSec1, btnFolder, btnPwsh, btnLog, btnCleanCache,
                lblSec2, _chkJumpIntoAction, _txtJumpTarget, lblHint, btnShutdown
            });
            return page;
        }

        private Panel BuildEnginePage()
        {
            var page = new Panel();
            var lbl = CreateSectionLabel("Engine, Steam && Performance Modules", new Point(20, 16));

            _chkSteam64 = new CheckBox
            {
                Text = "Enable 64-bit Steam Mode (required for CS2, Deadlock && newer Denuvo titles — next session)",
                Checked = Settings.Current.Steam64Enabled,
                Location = new Point(24, 56),
                AutoSize = true
            };

            _chkSteamInput = new CheckBox
            {
                Text = "Enable Steam Input Controller Layer (fixes gamepad detection issues — next session)",
                Checked = Settings.Current.SteamInputEnabled,
                Location = new Point(24, 92),
                AutoSize = true
            };

            _chkNvapi = new CheckBox
            {
                Text = "NVAPI GPU Boost: Force global 'Prefer Maximum Performance' power state",
                Checked = Settings.Current.EnableNvapiMaxPerf,
                Location = new Point(24, 128),
                AutoSize = true
            };

            _chkHotkeys = new CheckBox
            {
                Text = "Enable In-Session Keyboard Remapper (Ctrl+F4, Ctrl+L, Ctrl+Tab, Ctrl+Win)",
                Checked = Settings.Current.SessionHotkeysEnabled,
                Location = new Point(24, 164),
                AutoSize = true
            };

            _chkDotNet = new CheckBox
            {
                Text = "Auto-provision .NET 6.0 – 10.0 WindowsDesktop && ASP.NET Core Runtimes",
                Checked = Settings.Current.InstallDotNetRuntimes,
                Location = new Point(24, 200),
                AutoSize = true
            };

            _chkAutoHide = new CheckBox
            {
                Text = "Stealth Boot: Automatically hide console window once desktop initialization completes",
                Checked = Settings.Current.AutoHideConsole,
                Location = new Point(24, 236),
                AutoSize = true
            };

            page.Controls.AddRange(new Control[]
            {
                lbl, _chkSteam64, _chkSteamInput, _chkNvapi, _chkHotkeys, _chkDotNet, _chkAutoHide
            });
            return page;
        }

        private Panel BuildWallpaperPage()
        {
            var page = new Panel();
            var lbl = CreateSectionLabel("Desktop Wallpaper Studio", new Point(20, 16));

            bool isBing = Settings.Current.BingWallpaper;
            bool isCustom = !isBing && !string.IsNullOrWhiteSpace(Settings.Current.CustomWallpaperPath);

            _rbSignatureWall = new RadioButton
            {
                Text = "GFN Unchained Signature Dark Wallpaper (Default)",
                Checked = !isBing && !isCustom,
                Location = new Point(24, 56),
                AutoSize = true
            };

            _rbBingWall = new RadioButton
            {
                Text = "UHD Bing Photo of the Day (updates daily)",
                Checked = isBing,
                Location = new Point(24, 90),
                AutoSize = true
            };

            _rbCustomWall = new RadioButton
            {
                Text = "Custom Image File (.jpg / .jpeg / .png / .bmp on I:\\):",
                Checked = isCustom,
                Location = new Point(24, 124),
                AutoSize = true
            };

            _txtWallpaperPath = CreateTextBox(Settings.Current.CustomWallpaperPath, new Point(24, 154), 420);

            var btnBrowse = CreateCardButton("Browse...", new Point(454, 151), new Size(102, 30));
            btnBrowse.Click += (s, e) =>
            {
                using (var dlg = new OpenFileDialog
                {
                    Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|All files (*.*)|*.*"
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        _txtWallpaperPath.Text = dlg.FileName;
                        _rbCustomWall.Checked = true;
                    }
                }
            };

            var btnApplyNow = CreatePrimaryButton("Apply Wallpaper Now", new Point(24, 204), new Size(190, 36));
            btnApplyNow.Click += async (s, e) =>
            {
                SaveSettings();
                await DesktopManager.ApplyWallpaperAsync(_baseDirectory);
            };

            page.Controls.AddRange(new Control[]
            {
                lbl, _rbSignatureWall, _rbBingWall, _rbCustomWall, _txtWallpaperPath, btnBrowse, btnApplyNow
            });
            return page;
        }

        private Panel BuildStartupAndAppsPage()
        {
            var page = new Panel();
            var lblBatch = CreateSectionLabel("Startup Batch Script (StartupBatch.bat)", new Point(20, 12));

            _chkStartupBatch = new CheckBox
            {
                Text = "Execute StartupBatch.bat automatically on every session start",
                Checked = Settings.Current.RunStartupBatch,
                Location = new Point(22, 40),
                AutoSize = true
            };

            StartupRunner.EnsureBatchExists(_baseDirectory);
            string batchPath = StartupRunner.GetBatchPath(_baseDirectory);

            _txtBatchContent = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9.2f),
                Location = new Point(22, 68),
                Size = new Size(534, 130),
                BackColor = InputBg,
                ForeColor = Color.FromArgb(110, 231, 183),
                BorderStyle = BorderStyle.FixedSingle,
                Text = File.Exists(batchPath) ? File.ReadAllText(batchPath) : string.Empty
            };

            var btnRunBatchNow = CreateCardButton("▶ Test Script Now", new Point(416, 36), new Size(140, 26));
            btnRunBatchNow.Click += (s, e) =>
            {
                try
                {
                    SaveSettings();
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/k \"{StartupRunner.GetBatchPath(_baseDirectory)}\"",
                        WorkingDirectory = _baseDirectory,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not run StartupBatch.bat: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };

            var lblCustom = CreateSectionLabel("Add Custom Portable App (persisted on I:\\)", new Point(20, 212));

            var lblName = new Label { Text = "App Name:", Location = new Point(22, 244), AutoSize = true };
            _txtCustomAppName = CreateTextBox("", new Point(22, 264), 160);

            var lblExe = new Label { Text = "Main .exe Name:", Location = new Point(192, 244), AutoSize = true };
            _txtCustomAppExe = CreateTextBox("", new Point(192, 264), 170);

            var lblType = new Label { Text = "Type:", Location = new Point(372, 244), AutoSize = true };
            _cmbCustomAppType = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(372, 264),
                Width = 74,
                BackColor = InputBg,
                ForeColor = Color.White
            };
            _cmbCustomAppType.Items.AddRange(new object[] { "zip", "exe" });
            _cmbCustomAppType.SelectedIndex = 0;

            var lblUrl = new Label { Text = "Direct Download URL (.zip or .exe):", Location = new Point(22, 298), AutoSize = true };
            _txtCustomAppUrl = CreateTextBox("", new Point(22, 318), 424);

            var btnAddApp = CreatePrimaryButton("Install App", new Point(456, 314), new Size(100, 32));
            btnAddApp.Click += async (s, e) => await AddAndInstallCustomAppAsync();

            page.Controls.AddRange(new Control[]
            {
                lblBatch, _chkStartupBatch, btnRunBatchNow, _txtBatchContent,
                lblCustom, lblName, _txtCustomAppName, lblExe, _txtCustomAppExe,
                lblType, _cmbCustomAppType, lblUrl, _txtCustomAppUrl, btnAddApp
            });
            return page;
        }

        private async System.Threading.Tasks.Task AddAndInstallCustomAppAsync()
        {
            string name = _txtCustomAppName.Text.Trim();
            string exe = _txtCustomAppExe.Text.Trim();
            string url = _txtCustomAppUrl.Text.Trim();
            string type = _cmbCustomAppType.SelectedItem?.ToString() ?? "zip";

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(url))
            {
                MessageBox.Show("Please fill in App Name, Main .exe Name, and Direct Download URL.", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string customPath = Path.Combine(_baseDirectory, "custom-apps.json");
            var list = new List<AppEntry>();
            if (File.Exists(customPath))
            {
                try
                {
                    using (FileStream fs = File.OpenRead(customPath))
                    {
                        var ser = new DataContractJsonSerializer(typeof(List<AppEntry>));
                        list = (List<AppEntry>)ser.ReadObject(fs) ?? new List<AppEntry>();
                    }
                }
                catch { }
            }

            list.RemoveAll(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            list.Add(new AppEntry
            {
                Name = name,
                ExeName = exe,
                FileExtension = type,
                Url = url,
                Run = "false",
                Version = DateTime.UtcNow.ToString("yyyy.MM.dd.HHmm")
            });

            using (var ms = new MemoryStream())
            {
                var ser = new DataContractJsonSerializer(typeof(List<AppEntry>));
                ser.WriteObject(ms, list);
                File.WriteAllBytes(customPath, ms.ToArray());
            }

            await AppInstaller.InstallAllAsync(
                Path.Combine(_baseDirectory, "PortableApps"),
                manifestUrl: null,
                customAppsJsonPath: customPath,
                useBuiltInFallback: false);

            MessageBox.Show($"Installed '{name}' and saved to custom-apps.json!", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void OpenDirectoryInPortableExplorer(string directory)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string portableRoot = Path.Combine(_baseDirectory, "PortableApps");

                // GeForce NOW restricts built-in explorer.exe folder browsing; prefer portable Explorer++ or PeaZip.
                string explorerPp = FindPortableBinary(Path.Combine(portableRoot, "Explorer++"), "Explorer++.exe");
                if (!string.IsNullOrEmpty(explorerPp))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = explorerPp,
                        Arguments = $"\"{directory}\"",
                        WorkingDirectory = Path.GetDirectoryName(explorerPp),
                        UseShellExecute = true
                    });
                    return;
                }

                string peazip = FindPortableBinary(Path.Combine(portableRoot, "PeaZip File Explorer Archiver"), "PeaZip File Explorer Archiver.exe");
                if (!string.IsNullOrEmpty(peazip))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = peazip,
                        Arguments = $"\"{directory}\"",
                        WorkingDirectory = Path.GetDirectoryName(peazip),
                        UseShellExecute = true
                    });
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{directory}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open folder '{directory}': {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void LaunchPowerShell7()
        {
            try
            {
                // UseShellExecute = true allocates a brand-new visible console window instead of inheriting our hidden console.
                string pwsh = FindPortableBinary(Path.Combine(_baseDirectory, "SilentApps", "Powershell"), "pwsh.exe");
                if (!string.IsNullOrEmpty(pwsh))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = pwsh,
                        Arguments = $"-NoExit -WorkingDirectory \"{_baseDirectory}\"",
                        WorkingDirectory = _baseDirectory,
                        UseShellExecute = true
                    });
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    WorkingDirectory = _baseDirectory,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not launch PowerShell 7: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenSessionLog()
        {
            try
            {
                string logPath = Logger.LogFilePath;
                if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
                {
                    MessageBox.Show("No session log file exists yet.", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                // Built-in dark log viewer avoids GeForce NOW's AppLocker block on Windows notepad.exe.
                var viewer = new Form
                {
                    Text = $"GFN Unchained Session Log — {Path.GetFileName(logPath)}",
                    Size = new Size(760, 500),
                    StartPosition = FormStartPosition.CenterParent,
                    BackColor = BgDark,
                    ForeColor = Color.WhiteSmoke
                };

                var txt = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Both,
                    WordWrap = false,
                    Font = new Font("Consolas", 9.2f),
                    Dock = DockStyle.Fill,
                    BackColor = InputBg,
                    ForeColor = Color.FromArgb(167, 243, 208),
                    BorderStyle = BorderStyle.None
                };

                void LoadLogText()
                {
                    try
                    {
                        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (var sr = new StreamReader(fs, Encoding.UTF8))
                        {
                            txt.Text = sr.ReadToEnd();
                            txt.SelectionStart = txt.TextLength;
                            txt.ScrollToCaret();
                        }
                    }
                    catch (Exception readEx)
                    {
                        txt.Text = $"Could not read log: {readEx.Message}";
                    }
                }

                var bottom = new Panel
                {
                    Dock = DockStyle.Bottom,
                    Height = 46,
                    BackColor = SidebarBg
                };

                var btnRefresh = CreateCardButton("Refresh", new Point(12, 8), new Size(96, 30));
                btnRefresh.Click += (s, e) => LoadLogText();

                var btnCopy = CreateCardButton("Copy All", new Point(116, 8), new Size(96, 30));
                btnCopy.Click += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(txt.Text))
                        Clipboard.SetText(txt.Text);
                };

                var btnNpp = CreateCardButton("Open in Notepad++", new Point(220, 8), new Size(156, 30));
                btnNpp.Click += (s, e) =>
                {
                    string npp = FindPortableBinary(Path.Combine(_baseDirectory, "PortableApps", "Notepad++"), "notepad++.exe");
                    if (!string.IsNullOrEmpty(npp))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = npp,
                            Arguments = $"\"{logPath}\"",
                            WorkingDirectory = Path.GetDirectoryName(npp),
                            UseShellExecute = true
                        });
                    }
                    else
                    {
                        MessageBox.Show("Portable Notepad++ is not installed yet.", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                };

                bottom.Controls.AddRange(new Control[] { btnRefresh, btnCopy, btnNpp });
                viewer.Controls.Add(txt);
                viewer.Controls.Add(bottom);

                LoadLogText();
                viewer.Show(this);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open session log: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static string FindPortableBinary(string rootDir, string exeName)
        {
            if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir))
                return null;

            string direct = Path.Combine(rootDir, exeName);
            if (File.Exists(direct))
                return direct;

            try
            {
                foreach (string file in Directory.GetFiles(rootDir, exeName, SearchOption.AllDirectories))
                    return file;
            }
            catch { }

            return null;
        }

        private void SelectPage(int index)
        {
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visible = (i == index);
                _navButtons[i].BackColor = (i == index) ? CardBg : SidebarBg;
                _navButtons[i].ForeColor = (i == index) ? Emerald : Color.WhiteSmoke;
            }
        }

        private static Label CreateSectionLabel(string text, Point location) => new Label
        {
            Text = text,
            Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            ForeColor = Emerald,
            Location = location,
            AutoSize = true
        };

        private static TextBox CreateTextBox(string text, Point location, int width) => new TextBox
        {
            Text = text ?? string.Empty,
            Location = location,
            Width = width,
            BackColor = InputBg,
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        private static Button CreateCardButton(string text, Point location, Size size)
        {
            var btn = new Button
            {
                Text = text,
                Location = location,
                Size = size,
                BackColor = CardBg,
                ForeColor = Color.WhiteSmoke,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.2f, FontStyle.Bold)
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(45, 58, 76);
            return btn;
        }

        private static Button CreatePrimaryButton(string text, Point location, Size size)
        {
            var btn = new Button
            {
                Text = text,
                Location = location,
                Size = size,
                BackColor = Emerald,
                ForeColor = Color.FromArgb(10, 15, 20),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }

        private void SaveSettings()
        {
            Settings.Current.Steam64Enabled = _chkSteam64.Checked;
            Settings.Current.SteamInputEnabled = _chkSteamInput.Checked;
            Settings.Current.SessionHotkeysEnabled = _chkHotkeys.Checked;
            Settings.Current.InstallDotNetRuntimes = _chkDotNet.Checked;
            Settings.Current.EnableNvapiMaxPerf = _chkNvapi.Checked;
            Settings.Current.AutoHideConsole = _chkAutoHide.Checked;
            Settings.Current.JumpIntoActionEnabled = _chkJumpIntoAction.Checked;
            Settings.Current.JumpIntoActionTarget = _txtJumpTarget.Text.Trim();

            Settings.Current.BingWallpaper = _rbBingWall.Checked;
            Settings.Current.CustomWallpaperPath = _rbCustomWall.Checked ? _txtWallpaperPath.Text.Trim() : string.Empty;

            Settings.Current.RunStartupBatch = _chkStartupBatch.Checked;
            Settings.Save();

            SteamManager.ApplySteamInputPreference(Settings.Current.SteamInputEnabled);

            try
            {
                File.WriteAllText(StartupRunner.GetBatchPath(_baseDirectory), _txtBatchContent.Text, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save StartupBatch.bat: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
