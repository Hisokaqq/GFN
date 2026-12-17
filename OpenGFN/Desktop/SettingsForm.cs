using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenGFN.AI;
using OpenGFN.Cloud;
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

        private TextBox _txtGDriveClientId;
        private TextBox _txtGDriveClientSecret;
        private CheckBox _chkGDriveAutoBackup;
        private CheckBox _chkGDriveRestoreOnBoot;
        private ComboBox _cmbGDriveKeepCount;
        private Label _lblGDriveStatus;
        private Label _lblGDriveActivity;
        private Button _btnGDriveConnect;
        private Button _btnGDriveDisconnect;
        private Button _btnGDriveBackupNow;
        private Button _btnGDriveRestore;
        private ListBox _lstGDriveFolders;
        private Button _btnGDriveAddBrowse;
        private Button _btnGDriveAddPath;
        private Button _btnGDriveRemoveFolder;
        private Button _btnGDriveResetFolders;
        private TextBox _txtGeminiApiKey;
        private Label _lblGeminiStatus;
        private Label _lblGeminiJunctionStatus;

        // Local AI Runner (Dual Unrestricted Qwen4-35B-A3B / Qwen3.8-Flash-Next 125B • Thinking + Vision / Cherry Studio + Desktop MCP)
        private Label _lblLocalAiStatus;
        private Label _lblLocalAiPortBadge;
        private Label _lblLocalAiProgress;
        private DarkProgressBar _barLocalAiProgress;
        private Button _btnLocalAiInstall;
        private Button _btnLocalAiStartStop;
        private Button _btnLocalAiOpenChat;
        private Button _btnLocalAiOpenDir;
        private Button _btnLocalAiOpenLog;
        private CheckBox _chkLocalAiAutoStart;
        private CheckBox _chkLocalAiPcTools;
        private CheckBox _chkLocalAiDesktopControl;
        private ComboBox _cmbLocalAiConfirmMode;
        private Label _lblLocalAiEmergencyHint;
        private ComboBox _cmbLocalAiModelProfile;
        private Label _lblLocalAiFitBadge;
        private TextBox _txtLocalAiPort;
        private TextBox _txtLocalAiMcpPort;
        private ComboBox _cmbLocalAiContext;
        private TextBox _txtLocalAiGpuLayers;
        private TextBox _txtLocalAiModelUrl;
        private TextBox _txtLocalAiModelPath;
        private TextBox _txtLocalAiSystemPrompt;
        private Label _lblLocalAiApiHint;
        private System.Windows.Forms.Timer _localAiTimer;
        private CancellationTokenSource _localAiInstallCts;
        private bool _localAiInstalling;
        private bool _suppressLocalAiEvents;
        private int _localAiStatusRefreshInFlight;
        private LocalAiServerState _lastLocalAiState = LocalAiServerState.NotInstalled;

        private readonly CancellationTokenSource _formCts = new CancellationTokenSource();

        // Live System Specs & Resource Monitor
        private readonly SystemMonitor _systemMonitor = new SystemMonitor();
        private readonly ToolTip _toolTip = new ToolTip();
        private System.Windows.Forms.Timer _monitorTimer;
        private System.Windows.Forms.Timer _copyFeedbackTimer;
        private int _activePageIndex;
        private int _monitorRefreshInFlight;
        private SystemSpecsSnapshot _lastMonitorSnapshot;

        private Label _lblTelemetry;
        private Label _lblCpuPct;
        private Label _lblCpuName;
        private Label _lblCpuCores;
        private DarkProgressBar _barCpu;
        private Label _lblGpuPct;
        private Label _lblGpuName;
        private DarkProgressBar _barGpu;
        private Label _lblVram;
        private DarkProgressBar _barVram;
        private Label _lblRamPct;
        private Label _lblRamUsage;
        private Label _lblRamFree;
        private DarkProgressBar _barRam;
        private TopProcessesView _topProcessesView;
        private Button _btnCopySpecs;

        public SettingsForm(string baseDirectory)
        {
            _baseDirectory = baseDirectory;
            Text = "GFN Unchained Hub";
            Size = new Size(800, 660);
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
                Size = new Size(200, 546),
                BackColor = SidebarBg
            };

            // Content host
            var contentHost = new Panel
            {
                Location = new Point(200, 75),
                Size = new Size(584, 490),
                BackColor = BgDark
            };

            _pages = new[]
            {
                BuildOverviewPage(),
                BuildEnginePage(),
                BuildWallpaperPage(),
                BuildStartupAndAppsPage(),
                BuildCloudBackupPage(),
                BuildAntigravityPage(),
                BuildLocalAiPage()
            };

            foreach (Panel p in _pages)
            {
                p.Dock = DockStyle.Fill;
                p.Visible = false;
                contentHost.Controls.Add(p);
            }

            string[] navLabels =
            {
                "⚡  Overview",
                "🎮  Engine && Gaming",
                "🎨  Wallpaper Studio",
                "🚀  Startup && Apps",
                "☁  Cloud Backup",
                "✨  Antigravity && AI",
                "🧠  Local AI"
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
                Location = new Point(16, 492),
                AutoSize = true
            };
            sidebar.Controls.Add(lblFooterBrand);

            // Bottom Save bar
            var footerBar = new Panel
            {
                Location = new Point(200, 565),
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

            _monitorTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _monitorTimer.Tick += (s, e) => TriggerMonitorRefresh(primeFirst: false);

            _localAiTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _localAiTimer.Tick += (s, e) => TriggerLocalAiStatusRefresh();

            _copyFeedbackTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _copyFeedbackTimer.Tick += (s, e) =>
            {
                _copyFeedbackTimer.Stop();
                if (_btnCopySpecs != null && !_btnCopySpecs.IsDisposed)
                {
                    _btnCopySpecs.Text = "📋 Copy Specs";
                    _btnCopySpecs.ForeColor = Color.WhiteSmoke;
                }
            };

            Shown += (s, e) =>
            {
                UpdateMonitorTimerState();
                TriggerMonitorRefresh(primeFirst: true);
            };
            VisibleChanged += (s, e) => UpdateMonitorTimerState();
            Resize += (s, e) => UpdateMonitorTimerState();
            FormClosed += (s, e) =>
            {
                try { _monitorTimer?.Stop(); _monitorTimer?.Dispose(); } catch { }
                try { _localAiTimer?.Stop(); _localAiTimer?.Dispose(); } catch { }
                try { _copyFeedbackTimer?.Stop(); _copyFeedbackTimer?.Dispose(); } catch { }
                try { _localAiInstallCts?.Cancel(); _localAiInstallCts?.Dispose(); } catch { }
                try { _formCts.Cancel(); } catch { }
                try { _systemMonitor.Dispose(); } catch { }
                try { _toolTip.Dispose(); } catch { }
                _formCts.Dispose();
            };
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

            _lblTelemetry = new Label
            {
                Text = BuildTelemetrySummary(),
                Font = new Font("Consolas", 8.8f),
                ForeColor = TextMuted,
                TextAlign = ContentAlignment.TopRight,
                Location = new Point(440, 16),
                Size = new Size(330, 44),
                UseMnemonic = false
            };

            header.Controls.AddRange(new Control[] { lblTitle, lblSub, _lblTelemetry });
            return header;
        }

        private string BuildTelemetrySummary(string cachedDriveSummary = null)
        {
            string driveInfoText = !string.IsNullOrWhiteSpace(cachedDriveSummary)
                ? cachedDriveSummary
                : "I:\\ Storage: Ephemeral Mode";

            if (string.IsNullOrWhiteSpace(cachedDriveSummary))
            {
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
            }

            TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount & int.MaxValue);
            return $"{driveInfoText}\nCPU Threads: {Environment.ProcessorCount}  •  Up: {(int)uptime.TotalMinutes}m";
        }

        private Panel BuildOverviewPage()
        {
            var page = new Panel();

            // --- Live System Specs & Resource Monitor ---
            var lblSpecsHeader = CreateSectionLabel("System Specs && Resource Monitor", new Point(18, 9));

            _btnCopySpecs = CreateCardButton("📋 Copy Specs", new Point(452, 6), new Size(114, 26));
            _btnCopySpecs.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnCopySpecs.Cursor = Cursors.Hand;
            _btnCopySpecs.Click += async (s, e) => await CopySpecsToClipboardAsync();

            // CPU Card (178 x 98)
            var cpuCard = CreateMetricCard(new Point(18, 38), new Size(178, 98));
            var lblCpuTitle = new Label
            {
                Text = "CPU",
                Location = new Point(10, 8),
                Size = new Size(68, 16),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Emerald
            };
            _lblCpuPct = new Label
            {
                Text = "--%",
                Location = new Point(82, 6),
                Size = new Size(86, 18),
                Font = new Font("Consolas", 10f, FontStyle.Bold),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };
            _lblCpuName = new Label
            {
                Text = "Detecting CPU...",
                Location = new Point(10, 27),
                Size = new Size(158, 16),
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.WhiteSmoke,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _lblCpuCores = new Label
            {
                Text = $"{Environment.ProcessorCount} Threads",
                Location = new Point(10, 46),
                Size = new Size(158, 15),
                Font = new Font("Segoe UI", 7.8f),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _barCpu = new DarkProgressBar
            {
                Location = new Point(10, 72),
                Size = new Size(158, 10)
            };
            cpuCard.Controls.AddRange(new Control[] { lblCpuTitle, _lblCpuPct, _lblCpuName, _lblCpuCores, _barCpu });

            // GPU & VRAM Card (178 x 98)
            var gpuCard = CreateMetricCard(new Point(203, 38), new Size(178, 98));
            var lblGpuTitle = new Label
            {
                Text = "GPU && VRAM",
                Location = new Point(10, 8),
                Size = new Size(92, 16),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Emerald
            };
            _lblGpuPct = new Label
            {
                Text = "--%",
                Location = new Point(104, 6),
                Size = new Size(64, 18),
                Font = new Font("Consolas", 10f, FontStyle.Bold),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };
            _lblGpuName = new Label
            {
                Text = "Detecting GPU...",
                Location = new Point(10, 26),
                Size = new Size(158, 15),
                Font = new Font("Segoe UI", 8f),
                ForeColor = Color.WhiteSmoke,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _barGpu = new DarkProgressBar
            {
                Location = new Point(10, 45),
                Size = new Size(158, 7)
            };
            _lblVram = new Label
            {
                Text = "VRAM: -- / -- GB",
                Location = new Point(10, 58),
                Size = new Size(158, 15),
                Font = new Font("Segoe UI", 7.8f),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _barVram = new DarkProgressBar
            {
                Location = new Point(10, 76),
                Size = new Size(158, 7)
            };
            gpuCard.Controls.AddRange(new Control[] { lblGpuTitle, _lblGpuPct, _lblGpuName, _barGpu, _lblVram, _barVram });

            // RAM Card (178 x 98)
            var ramCard = CreateMetricCard(new Point(388, 38), new Size(178, 98));
            var lblRamTitle = new Label
            {
                Text = "RAM",
                Location = new Point(10, 8),
                Size = new Size(68, 16),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Emerald
            };
            _lblRamPct = new Label
            {
                Text = "--%",
                Location = new Point(82, 6),
                Size = new Size(86, 18),
                Font = new Font("Consolas", 10f, FontStyle.Bold),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };
            _lblRamUsage = new Label
            {
                Text = "-- / -- GB",
                Location = new Point(10, 27),
                Size = new Size(158, 16),
                Font = new Font("Segoe UI", 8.3f, FontStyle.Bold),
                ForeColor = Color.WhiteSmoke,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _lblRamFree = new Label
            {
                Text = "Sampling memory...",
                Location = new Point(10, 46),
                Size = new Size(158, 15),
                Font = new Font("Segoe UI", 7.8f),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };
            _barRam = new DarkProgressBar
            {
                Location = new Point(10, 72),
                Size = new Size(158, 10)
            };
            ramCard.Controls.AddRange(new Control[] { lblRamTitle, _lblRamPct, _lblRamUsage, _lblRamFree, _barRam });

            // Compact Top Processes Card (548 x 100)
            var procCard = CreateMetricCard(new Point(18, 142), new Size(548, 100));
            var lblProcTitle = new Label
            {
                Text = "TOP PROCESSES (CPU / RAM)",
                Location = new Point(10, 5),
                Size = new Size(260, 15),
                Font = new Font("Segoe UI", 7.8f, FontStyle.Bold),
                ForeColor = Emerald
            };
            var lblProcCols = new Label
            {
                Text = "CPU          RAM",
                Location = new Point(388, 5),
                Size = new Size(144, 15),
                Font = new Font("Consolas", 7.8f, FontStyle.Bold),
                ForeColor = TextMuted,
                TextAlign = ContentAlignment.TopRight
            };
            _topProcessesView = new TopProcessesView
            {
                Location = new Point(8, 22),
                Size = new Size(532, 74)
            };
            procCard.Controls.AddRange(new Control[] { lblProcTitle, lblProcCols, _topProcessesView });

            // --- Quick Session Actions ---
            var lblSec1 = CreateSectionLabel("Quick Session Actions", new Point(18, 248));

            var btnFolder = CreateCardButton("📂  Open Unchained Folder", new Point(18, 272), new Size(268, 30));
            btnFolder.Click += (s, e) => OpenDirectoryInPortableExplorer(_baseDirectory);

            var btnPwsh = CreateCardButton("💻  Launch PowerShell 7 (pwsh)", new Point(298, 272), new Size(268, 30));
            btnPwsh.Click += (s, e) => LaunchPowerShell7();

            var btnLog = CreateCardButton("📜  View Session Log", new Point(18, 308), new Size(268, 30));
            btnLog.Click += (s, e) => OpenSessionLog();

            var btnCleanCache = CreateCardButton("🧹  Clean Temp && DXCache", new Point(298, 308), new Size(268, 30));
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

            // --- Jump Into Action ---
            var lblSec2 = CreateSectionLabel("Jump Into Action (Auto-Launch After Boot)", new Point(18, 346));

            _chkJumpIntoAction = new CheckBox
            {
                Text = "Automatically launch a Steam game (AppID / steam://run/<id>) or program (.exe / .lnk):",
                Checked = Settings.Current.JumpIntoActionEnabled,
                Location = new Point(20, 370),
                AutoSize = true
            };

            _txtJumpTarget = CreateTextBox(Settings.Current.JumpIntoActionTarget, new Point(20, 394), 546);

            var lblHint = new Label
            {
                Text = "Tip: '730' for CS2 or I:\\App.exe  •  Hotkeys: Alt+Tab, Ctrl+Tab, Ctrl+F4, Ctrl+L, Ctrl+Win",
                Font = new Font("Segoe UI", 8f),
                ForeColor = TextMuted,
                Location = new Point(20, 420),
                Size = new Size(546, 18),
                AutoEllipsis = true
            };

            // --- Shutdown Session ---
            var btnShutdown = new Button
            {
                Text = "⏻  Shutdown Session (Flush Saves && Exit GFN)",
                Location = new Point(18, 446),
                Size = new Size(548, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(127, 29, 29),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.6f, FontStyle.Bold),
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
                lblSpecsHeader, _btnCopySpecs, cpuCard, gpuCard, ramCard, procCard,
                lblSec1, btnFolder, btnPwsh, btnLog, btnCleanCache,
                lblSec2, _chkJumpIntoAction, _txtJumpTarget, lblHint, btnShutdown
            });
            return page;
        }

        private static Panel CreateMetricCard(Point location, Size size)
        {
            var card = new Panel
            {
                Location = location,
                Size = size,
                BackColor = CardBg
            };
            card.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(45, 58, 76), 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                }
            };
            return card;
        }

        private void UpdateMonitorTimerState()
        {
            if (IsDisposed || Disposing)
                return;

            bool isVisibleWindow = Visible && WindowState != FormWindowState.Minimized;

            if (_monitorTimer != null)
            {
                bool shouldRun = isVisibleWindow && _activePageIndex == 0;
                if (shouldRun && !_monitorTimer.Enabled)
                    _monitorTimer.Start();
                else if (!shouldRun && _monitorTimer.Enabled)
                    _monitorTimer.Stop();
            }

            if (_localAiTimer != null)
            {
                bool shouldRunAi = isVisibleWindow && _activePageIndex == 6;
                if (shouldRunAi && !_localAiTimer.Enabled)
                    _localAiTimer.Start();
                else if (!shouldRunAi && _localAiTimer.Enabled)
                    _localAiTimer.Stop();
            }
        }

        private void TriggerMonitorRefresh(bool primeFirst)
        {
            if (IsDisposed || Disposing || !IsHandleCreated)
                return;

            if (!primeFirst && (!Visible || WindowState == FormWindowState.Minimized || _activePageIndex != 0))
                return;

            if (Interlocked.CompareExchange(ref _monitorRefreshInFlight, 1, 0) != 0)
                return;

            CancellationToken ct = _formCts.Token;
            Task.Run(() =>
            {
                try
                {
                    if (ct.IsCancellationRequested)
                        return;

                    if (primeFirst)
                    {
                        _systemMonitor.PrimeBaselines();
                        // Short warm-up interval so the very first rendered snapshot has live CPU % and process CPU %.
                        if (ct.WaitHandle.WaitOne(350))
                            return;
                    }

                    if (ct.IsCancellationRequested)
                        return;

                    SystemSpecsSnapshot snapshot = _systemMonitor.CaptureSnapshot(_baseDirectory, maxProcesses: 5);
                    if (ct.IsCancellationRequested)
                        return;

                    if (IsHandleCreated && !IsDisposed && !Disposing)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            if (!IsDisposed && !Disposing)
                                ApplyMonitorSnapshot(snapshot);
                        }));
                    }
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _monitorRefreshInFlight, 0);
                }
            }, ct);
        }

        private void ApplyMonitorSnapshot(SystemSpecsSnapshot snapshot)
        {
            if (snapshot == null)
                return;

            _lastMonitorSnapshot = snapshot;

            // CPU
            _lblCpuPct.Text = string.Format(CultureInfo.InvariantCulture, "{0:F0}%", snapshot.CpuUsagePercent);
            _lblCpuPct.ForeColor = GetUsageColor(snapshot.CpuUsagePercent);
            _lblCpuName.Text = snapshot.CpuName;
            _lblCpuCores.Text = $"{snapshot.PhysicalCores} Cores / {snapshot.LogicalThreads} Threads";
            _barCpu.Value = snapshot.CpuUsagePercent;
            _toolTip.SetToolTip(_lblCpuName, snapshot.CpuName);

            // GPU & VRAM
            GpuMetrics gpu = snapshot.Gpu ?? new GpuMetrics();
            _lblGpuName.Text = gpu.Name;
            _toolTip.SetToolTip(_lblGpuName, gpu.Name);

            if (gpu.HasUsage)
            {
                _lblGpuPct.Text = string.Format(CultureInfo.InvariantCulture, "{0:F0}%", gpu.UsagePercent);
                _lblGpuPct.ForeColor = GetUsageColor(gpu.UsagePercent);
                _barGpu.Value = gpu.UsagePercent;
            }
            else
            {
                _lblGpuPct.Text = "N/A";
                _lblGpuPct.ForeColor = TextMuted;
                _barGpu.Value = 0;
            }

            if (gpu.VramTotalBytes > 0)
            {
                _lblVram.Text = "VRAM: " + SystemMonitor.FormatVramPair(gpu.VramUsedBytes, gpu.VramTotalBytes);
                _barVram.Value = gpu.VramUsagePercent;
                _toolTip.SetToolTip(_lblVram, $"VRAM Usage: {gpu.VramUsagePercent:F0}% ({gpu.Source})");
            }
            else
            {
                _lblVram.Text = "VRAM: N/A";
                _barVram.Value = 0;
            }

            // RAM
            if (snapshot.RamTotalBytes > 0)
            {
                _lblRamPct.Text = string.Format(CultureInfo.InvariantCulture, "{0:F0}%", snapshot.RamUsagePercent);
                _lblRamPct.ForeColor = GetUsageColor(snapshot.RamUsagePercent);
                _lblRamUsage.Text = SystemMonitor.FormatRamPair(snapshot.RamUsedBytes, snapshot.RamTotalBytes);
                ulong freeBytes = snapshot.RamTotalBytes > snapshot.RamUsedBytes
                    ? snapshot.RamTotalBytes - snapshot.RamUsedBytes
                    : 0UL;
                _lblRamFree.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:F1} GB available",
                    SystemMonitor.BytesToGiB(freeBytes));
                _barRam.Value = snapshot.RamUsagePercent;
            }
            else
            {
                _lblRamPct.Text = "N/A";
                _lblRamPct.ForeColor = TextMuted;
                _lblRamUsage.Text = "N/A";
                _lblRamFree.Text = string.Empty;
                _barRam.Value = 0;
            }

            // Top Processes
            _topProcessesView.SetProcesses(snapshot.TopProcesses);

            // Header uptime/storage refresh
            if (_lblTelemetry != null && !_lblTelemetry.IsDisposed)
                _lblTelemetry.Text = BuildTelemetrySummary(snapshot.WorkspaceDriveSummary);
        }

        private async Task CopySpecsToClipboardAsync()
        {
            try
            {
                SystemSpecsSnapshot snapshot = _lastMonitorSnapshot;
                if (snapshot == null)
                {
                    _btnCopySpecs.Enabled = false;
                    snapshot = await Task.Run(() => _systemMonitor.CaptureSnapshot(_baseDirectory, maxProcesses: 5), _formCts.Token);
                    if (!IsDisposed && !Disposing)
                        ApplyMonitorSnapshot(snapshot);
                }

                string summary = SystemMonitor.FormatSpecsSummary(snapshot);
                Clipboard.SetText(summary);

                if (_btnCopySpecs != null && !_btnCopySpecs.IsDisposed)
                {
                    _btnCopySpecs.Text = "✓ Copied!";
                    _btnCopySpecs.ForeColor = Emerald;
                    _copyFeedbackTimer.Stop();
                    _copyFeedbackTimer.Start();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not copy specs to clipboard: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (_btnCopySpecs != null && !_btnCopySpecs.IsDisposed)
                    _btnCopySpecs.Enabled = true;
            }
        }

        private static Color GetUsageColor(double percent)
        {
            if (percent >= 90.0)
                return Color.FromArgb(248, 113, 113); // Red
            if (percent >= 70.0)
                return Color.FromArgb(251, 191, 36);  // Amber
            return Emerald;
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
                Text = "Enable In-Session Keyboard Remapper (Alt+Tab, Ctrl+Tab, Ctrl+F4, Ctrl+L, Ctrl+Win)",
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

                string peazipDir = Path.Combine(portableRoot, "PeaZip File Explorer Archiver");
                string peazip = FindPortableBinary(peazipDir, "peazip.exe")
                    ?? FindPortableBinary(peazipDir, "PeaZip File Explorer Archiver.exe");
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
            OpenLogViewer(Logger.LogFilePath, "GFN Unchained Session Log");
        }

        private void OpenLogViewer(string logPath, string titlePrefix)
        {
            try
            {
                if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath))
                {
                    MessageBox.Show("No log file exists yet.", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                // Built-in dark log viewer avoids GeForce NOW's AppLocker block on Windows notepad.exe.
                var viewer = new Form
                {
                    Text = $"{titlePrefix} — {Path.GetFileName(logPath)}",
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
            _activePageIndex = index;
            for (int i = 0; i < _pages.Length; i++)
            {
                _pages[i].Visible = (i == index);
                _navButtons[i].BackColor = (i == index) ? CardBg : SidebarBg;
                _navButtons[i].ForeColor = (i == index) ? Emerald : Color.WhiteSmoke;
            }

            UpdateMonitorTimerState();
            if (index == 0 && IsHandleCreated && Visible)
                TriggerMonitorRefresh(primeFirst: false);
            else if (index == 6 && IsHandleCreated && Visible)
                TriggerLocalAiStatusRefresh();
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

        private Panel BuildCloudBackupPage()
        {
            var page = new Panel();
            GoogleDriveTokenStore store = GoogleDriveAuth.LoadStore(_baseDirectory);

            var lblSec1 = CreateSectionLabel("Google Drive Cloud Sync (OAuth2 via Waterfox)", new Point(20, 6));

            _lblGDriveStatus = new Label
            {
                Location = new Point(22, 28),
                Size = new Size(534, 18),
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
                ForeColor = TextMuted
            };

            var lblClientId = new Label
            {
                Text = "OAuth Client ID (Desktop App):",
                Location = new Point(22, 48),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.4f),
                ForeColor = TextMuted
            };
            _txtGDriveClientId = CreateTextBox(store.ClientId, new Point(22, 65), 263);

            var lblClientSecret = new Label
            {
                Text = "Client Secret (optional):",
                Location = new Point(293, 48),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.4f),
                ForeColor = TextMuted
            };
            _txtGDriveClientSecret = CreateTextBox(store.ClientSecret, new Point(293, 65), 263);
            _txtGDriveClientSecret.UseSystemPasswordChar = true;

            _btnGDriveConnect = CreatePrimaryButton("🔗  Connect Google Drive", new Point(22, 93), new Size(263, 28));
            _btnGDriveConnect.Click += async (s, e) =>
            {
                string cid = _txtGDriveClientId.Text.Trim();
                string csec = _txtGDriveClientSecret.Text.Trim();
                if (string.IsNullOrWhiteSpace(cid))
                {
                    MessageBox.Show(
                        "Enter your Google Cloud Desktop OAuth Client ID first (scope: drive.file).\n\nTokens are saved in plain JSON under I:\\Apps\\GFNUnchained\\gdrive-auth.json so future GFN sessions refresh silently.",
                        "GFN Unchained — Google Drive",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                SetGDriveButtonsBusy(true, "Waiting for Google sign-in in Waterfox...");
                try
                {
                    await GoogleDriveAuth.ConnectAsync(_baseDirectory, cid, csec, _formCts.Token);
                    _lblGDriveActivity.Text = "Connected! Refresh token saved for future GFN sessions.";
                }
                catch (OperationCanceledException)
                {
                    _lblGDriveActivity.Text = "Google sign-in cancelled.";
                }
                catch (Exception ex)
                {
                    _lblGDriveActivity.Text = $"Connect failed: {ex.Message}";
                    MessageBox.Show($"Google Drive connection failed:\n{ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    RefreshGDriveUiState();
                }
            };

            _btnGDriveDisconnect = CreateCardButton("🔌  Disconnect", new Point(293, 93), new Size(263, 28));
            _btnGDriveDisconnect.Click += async (s, e) =>
            {
                DialogResult confirm = MessageBox.Show(
                    "Disconnect Google Drive and clear saved tokens from this workspace?",
                    "GFN Unchained — Disconnect Drive",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (confirm != DialogResult.Yes)
                    return;

                SetGDriveButtonsBusy(true, "Disconnecting Google Drive...");
                try
                {
                    await GoogleDriveAuth.DisconnectAsync(_baseDirectory);
                    _lblGDriveActivity.Text = "Disconnected from Google Drive.";
                }
                finally
                {
                    RefreshGDriveUiState();
                }
            };

            _chkGDriveAutoBackup = new CheckBox
            {
                Text = "Auto-Backup every 5 min (changed saves only) + final sync on Shutdown",
                Checked = Settings.Current.GoogleDriveAutoBackupEnabled,
                Location = new Point(22, 127),
                AutoSize = true
            };

            _chkGDriveRestoreOnBoot = new CheckBox
            {
                Text = "Auto-Restore missing or newer saves && configs from Drive on boot",
                Checked = Settings.Current.GoogleDriveRestoreOnBoot,
                Location = new Point(22, 148),
                AutoSize = true
            };

            var lblKeep = new Label
            {
                Text = "Snapshots per folder:",
                Location = new Point(22, 174),
                AutoSize = true,
                ForeColor = TextMuted
            };
            _cmbGDriveKeepCount = new ComboBox
            {
                Location = new Point(156, 170),
                Width = 54,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = InputBg,
                ForeColor = Color.White
            };
            _cmbGDriveKeepCount.Items.AddRange(new object[] { "3", "4", "5" });
            int keep = GoogleDriveBackupService.ClampSnapshotRetention(Settings.Current.GoogleDriveSnapshotsToKeep);
            _cmbGDriveKeepCount.SelectedItem = keep.ToString();

            var lblBuiltInHint = new Label
            {
                Text = "(+ Profile, Registry && I:\\...\\Game Saves always included)",
                Location = new Point(220, 174),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };

            var lblSecFolders = CreateSectionLabel("Included Save Folders (C:\\ && Custom Paths)", new Point(20, 200));

            _lstGDriveFolders = new ListBox
            {
                Location = new Point(22, 222),
                Size = new Size(534, 82),
                BackColor = InputBg,
                ForeColor = Color.WhiteSmoke,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 8.6f),
                IntegralHeight = false
            };

            _btnGDriveAddBrowse = CreateCardButton("+ Browse...", new Point(22, 309), new Size(126, 28));
            _btnGDriveAddBrowse.Click += (s, e) => BrowseAndAddBackupFolder();

            _btnGDriveAddPath = CreateCardButton("+ Add Path", new Point(156, 309), new Size(126, 28));
            _btnGDriveAddPath.Click += (s, e) => PromptAndAddBackupFolder();

            _btnGDriveRemoveFolder = CreateCardButton("− Remove", new Point(290, 309), new Size(126, 28));
            _btnGDriveRemoveFolder.Click += (s, e) => RemoveSelectedBackupFolder();

            _btnGDriveResetFolders = CreateCardButton("↺ Defaults", new Point(424, 309), new Size(132, 28));
            _btnGDriveResetFolders.Click += (s, e) => ResetDefaultBackupFolders();

            _btnGDriveBackupNow = CreateCardButton("⬆  Backup Now", new Point(22, 343), new Size(263, 34));
            _btnGDriveBackupNow.Click += async (s, e) =>
            {
                SaveCloudPreferencesOnly();
                SetGDriveButtonsBusy(true, "Zipping && uploading changed saves and configs...");
                try
                {
                    BackupRunResult res = await GoogleDriveBackupService.BackupAsync(_baseDirectory, force: true, _formCts.Token);
                    _lblGDriveActivity.Text = res.UploadedTargets > 0
                        ? $"Backed up {res.UploadedTargets} target(s) ({BootProfiler.FormatSizeWithGb(res.TotalUploadedBytes)})."
                        : "Nothing to back up yet (no config or save files found).";
                }
                catch (Exception ex)
                {
                    _lblGDriveActivity.Text = $"Backup failed: {ex.Message}";
                    MessageBox.Show($"Google Drive backup failed:\n{ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    RefreshGDriveUiState();
                }
            };

            _btnGDriveRestore = CreateCardButton("⬇  Restore from Drive", new Point(293, 343), new Size(263, 34));
            _btnGDriveRestore.Click += async (s, e) =>
            {
                SaveCloudPreferencesOnly();
                DialogResult choice = MessageBox.Show(
                    "Click YES to restore only missing or newer files from Google Drive.\n" +
                    "Click NO to overwrite ALL local configs and saves with latest.zip from Drive.\n" +
                    "Click CANCEL to abort.",
                    "GFN Unchained — Restore from Google Drive",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);
                if (choice == DialogResult.Cancel)
                    return;

                bool onlyMissingOrOlder = (choice == DialogResult.Yes);
                SetGDriveButtonsBusy(true, "Downloading latest snapshots from Google Drive...");
                try
                {
                    RestoreRunResult res = await GoogleDriveBackupService.RestoreAsync(_baseDirectory, onlyMissingOrOlder, _formCts.Token);
                    if (res.RestoredFiles > 0)
                    {
                        Settings.Load(_baseDirectory);
                        RefreshGDriveFoldersList();
                        if (_txtGeminiApiKey != null)
                            _txtGeminiApiKey.Text = Settings.Current.GeminiApiKey ?? string.Empty;
                        GeminiPersistenceManager.ApplyGeminiApiKey(Settings.Current.GeminiApiKey, _baseDirectory);
                        RefreshGeminiUiState();
                        ReloadLocalAiInputsFromSettings();
                        TriggerLocalAiStatusRefresh();
                    }

                    _lblGDriveActivity.Text = $"Restored {res.RestoredFiles} file(s) across {res.RestoredTargets} target(s) ({res.SkippedFiles} skipped).";
                    MessageBox.Show(
                        $"Restore complete:\n• {res.RestoredFiles} file(s) restored across {res.RestoredTargets} target(s)\n• {res.SkippedFiles} file(s) skipped",
                        "GFN Unchained — Google Drive",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    _lblGDriveActivity.Text = $"Restore failed: {ex.Message}";
                    MessageBox.Show($"Google Drive restore failed:\n{ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    RefreshGDriveUiState();
                }
            };

            _lblGDriveActivity = new Label
            {
                Text = "Skips PortableApps, Temp && Cache folders automatically. Add/remove any C:\\ or I:\\ folder above.",
                Location = new Point(22, 382),
                Size = new Size(534, 24),
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };

            page.Controls.AddRange(new Control[]
            {
                lblSec1, _lblGDriveStatus,
                lblClientId, _txtGDriveClientId, lblClientSecret, _txtGDriveClientSecret,
                _btnGDriveConnect, _btnGDriveDisconnect,
                _chkGDriveAutoBackup, _chkGDriveRestoreOnBoot,
                lblKeep, _cmbGDriveKeepCount, lblBuiltInHint,
                lblSecFolders, _lstGDriveFolders,
                _btnGDriveAddBrowse, _btnGDriveAddPath, _btnGDriveRemoveFolder, _btnGDriveResetFolders,
                _btnGDriveBackupNow, _btnGDriveRestore, _lblGDriveActivity
            });

            RefreshGDriveFoldersList();
            RefreshGDriveUiState();
            return page;
        }

        private void RefreshGDriveFoldersList()
        {
            if (_lstGDriveFolders == null)
                return;

            _lstGDriveFolders.BeginUpdate();
            _lstGDriveFolders.Items.Clear();
            if (Settings.Current.GoogleDriveExtraFolders != null)
            {
                foreach (string folder in Settings.Current.GoogleDriveExtraFolders)
                {
                    if (!string.IsNullOrWhiteSpace(folder))
                        _lstGDriveFolders.Items.Add(folder);
                }
            }
            _lstGDriveFolders.EndUpdate();
        }

        private void TryAddBackupFolder(string rawPath)
        {
            if (!GoogleDriveBackupService.TryValidateCustomFolderPath(
                rawPath, _baseDirectory, out string normalized, out string error))
            {
                MessageBox.Show(error, "GFN Unchained — Backup Folders", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (Settings.Current.GoogleDriveExtraFolders == null)
                Settings.Current.GoogleDriveExtraFolders = new List<string>();

            foreach (string existing in Settings.Current.GoogleDriveExtraFolders)
            {
                if (string.Equals(
                    GoogleDriveBackupService.NormalizeConfiguredFolderPath(existing),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
                {
                    _lblGDriveActivity.Text = $"Folder already in list: {normalized}";
                    return;
                }
            }

            Settings.Current.GoogleDriveExtraFolders.Add(normalized);
            Settings.Save();
            RefreshGDriveFoldersList();
            _lstGDriveFolders.SelectedIndex = _lstGDriveFolders.Items.Count - 1;
            _lblGDriveActivity.Text = $"Added backup folder: {normalized}";
        }

        private void BrowseAndAddBackupFolder()
        {
            try
            {
                using (var dlg = new FolderBrowserDialog
                {
                    Description = "Select a folder to include in Google Drive Auto-Backup",
                    ShowNewFolderButton = false
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        TryAddBackupFolder(dlg.SelectedPath);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Folder picker was unavailable ({ex.Message}).\nUse '+ Add Path' to enter or paste the folder path directly.",
                    "GFN Unchained — Backup Folders",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }

        private void PromptAndAddBackupFolder()
        {
            using (var dlg = new Form
            {
                Text = "Add Backup Folder",
                Size = new Size(520, 218),
                StartPosition = FormStartPosition.CenterParent,
                BackColor = BgDark,
                ForeColor = Color.WhiteSmoke,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            })
            {
                var lblPrompt = new Label
                {
                    Text = "Folder path to back up (supports %USERPROFILE%, %APPDATA%, %LOCALAPPDATA%):",
                    Location = new Point(16, 14),
                    Size = new Size(476, 20),
                    ForeColor = TextMuted
                };

                var txtPath = CreateTextBox(string.Empty, new Point(16, 38), 472);

                var lblQuick = new Label
                {
                    Text = "Quick prefixes:",
                    Location = new Point(16, 72),
                    AutoSize = true,
                    Font = new Font("Segoe UI", 8.4f),
                    ForeColor = TextMuted
                };

                var quickPresets = new[]
                {
                    new { Label = "%APPDATA%", Path = @"%APPDATA%\" },
                    new { Label = "%LOCALAPPDATA%", Path = @"%LOCALAPPDATA%\" },
                    new { Label = "Documents", Path = @"%USERPROFILE%\Documents\" },
                    new { Label = "Saved Games", Path = @"%USERPROFILE%\Saved Games\" }
                };
                int px = 16;
                foreach (var preset in quickPresets)
                {
                    string targetPath = preset.Path;
                    int w = preset.Label.Length > 12 ? 124 : (preset.Label.Length > 9 ? 110 : 104);
                    var chip = CreateCardButton(preset.Label, new Point(px, 92), new Size(w, 26));
                    chip.Font = new Font("Consolas", 8f);
                    chip.Click += (s, e) =>
                    {
                        txtPath.Text = targetPath;
                        txtPath.SelectionStart = txtPath.TextLength;
                        txtPath.Focus();
                    };
                    dlg.Controls.Add(chip);
                    px += w + 8;
                }

                var btnOk = CreatePrimaryButton("Add Folder", new Point(282, 134), new Size(106, 32));
                var btnCancel = CreateCardButton("Cancel", new Point(396, 134), new Size(92, 32));
                btnCancel.DialogResult = DialogResult.Cancel;

                btnOk.Click += (s, e) =>
                {
                    if (!GoogleDriveBackupService.TryValidateCustomFolderPath(
                        txtPath.Text, _baseDirectory, out _, out string error))
                    {
                        MessageBox.Show(error, "GFN Unchained — Backup Folders", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                dlg.Controls.AddRange(new Control[] { lblPrompt, txtPath, lblQuick, btnOk, btnCancel });

                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    TryAddBackupFolder(txtPath.Text);
                }
            }
        }

        private void RemoveSelectedBackupFolder()
        {
            if (_lstGDriveFolders.SelectedIndex < 0)
            {
                _lblGDriveActivity.Text = "Select a folder in the list first to remove it.";
                return;
            }

            string selected = _lstGDriveFolders.SelectedItem?.ToString();
            if (string.IsNullOrEmpty(selected))
                return;

            Settings.Current.GoogleDriveExtraFolders?.RemoveAll(
                f => string.Equals(f, selected, StringComparison.OrdinalIgnoreCase));
            Settings.Save();
            RefreshGDriveFoldersList();
            _lblGDriveActivity.Text = $"Removed backup folder: {selected}";
        }

        private void ResetDefaultBackupFolders()
        {
            DialogResult confirm = MessageBox.Show(
                "Reset included save folders to the 4 defaults?\n\n" +
                "• %USERPROFILE%\\Documents\n" +
                "• %USERPROFILE%\\Saved Games\n" +
                "• %USERPROFILE%\\AppData\\LocalLow\n" +
                "• C:\\Program Files (x86)\\Steam\\userdata",
                "GFN Unchained — Reset Defaults",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes)
                return;

            Settings.Current.GoogleDriveExtraFolders = Settings.CreateDefaultGoogleDriveExtraFolders();
            Settings.Save();
            RefreshGDriveFoldersList();
            _lblGDriveActivity.Text = "Restored default C:\\ save backup folders.";
        }

        private void SetGDriveButtonsBusy(bool busy, string statusText)
        {
            _btnGDriveConnect.Enabled = !busy;
            _btnGDriveDisconnect.Enabled = !busy;
            _btnGDriveBackupNow.Enabled = !busy;
            _btnGDriveRestore.Enabled = !busy;
            _btnGDriveAddBrowse.Enabled = !busy;
            _btnGDriveAddPath.Enabled = !busy;
            _btnGDriveRemoveFolder.Enabled = !busy;
            _btnGDriveResetFolders.Enabled = !busy;
            if (!string.IsNullOrEmpty(statusText))
                _lblGDriveActivity.Text = statusText;
        }

        private void RefreshGDriveUiState()
        {
            GoogleDriveTokenStore store = GoogleDriveAuth.LoadStore(_baseDirectory);
            bool connected = store.HasRefreshToken && !string.IsNullOrWhiteSpace(store.ClientId);
            string lastBackup = GoogleDriveBackupService.GetLastBackupDisplay(_baseDirectory);

            if (connected)
            {
                string who = string.IsNullOrWhiteSpace(store.AccountEmail) ? "Connected Account" : store.AccountEmail;
                _lblGDriveStatus.Text = $"●  Connected: {who}   |   Last backup: {lastBackup}";
                _lblGDriveStatus.ForeColor = Emerald;
            }
            else
            {
                _lblGDriveStatus.Text = $"○  Not connected   |   Last backup: {lastBackup}";
                _lblGDriveStatus.ForeColor = TextMuted;
            }

            _btnGDriveConnect.Enabled = true;
            _btnGDriveConnect.Text = connected ? "🔄  Reconnect Drive" : "🔗  Connect Google Drive";
            _btnGDriveDisconnect.Enabled = connected;
            _btnGDriveBackupNow.Enabled = connected;
            _btnGDriveRestore.Enabled = connected;
            _btnGDriveAddBrowse.Enabled = true;
            _btnGDriveAddPath.Enabled = true;
            _btnGDriveRemoveFolder.Enabled = true;
            _btnGDriveResetFolders.Enabled = true;
        }

        private void SaveCloudPreferencesOnly()
        {
            Settings.Current.GoogleDriveAutoBackupEnabled = _chkGDriveAutoBackup.Checked;
            Settings.Current.GoogleDriveRestoreOnBoot = _chkGDriveRestoreOnBoot.Checked;
            if (_cmbGDriveKeepCount.SelectedItem != null &&
                int.TryParse(_cmbGDriveKeepCount.SelectedItem.ToString(), out int keep))
            {
                Settings.Current.GoogleDriveSnapshotsToKeep = GoogleDriveBackupService.ClampSnapshotRetention(keep);
            }
            Settings.Save();

            GoogleDriveTokenStore store = GoogleDriveAuth.LoadStore(_baseDirectory);
            string cid = _txtGDriveClientId.Text.Trim();
            string csec = _txtGDriveClientSecret.Text.Trim();
            if (!string.Equals(store.ClientId, cid, StringComparison.Ordinal) ||
                !string.Equals(store.ClientSecret, csec, StringComparison.Ordinal))
            {
                store.ClientId = cid;
                store.ClientSecret = csec;
                GoogleDriveAuth.SaveStore(_baseDirectory, store);
            }
        }

        private Panel BuildAntigravityPage()
        {
            var page = new Panel();

            var lblSec1 = CreateSectionLabel("Antigravity / Gemini Credentials (OAuth Auto-Sync + Optional API Key)", new Point(20, 14));

            var lblKeyHint = new Label
            {
                Text = "Optional GEMINI_API_KEY (saved in settings.json on I:\\ && injected into HKCU\\Environment on boot):",
                Location = new Point(22, 42),
                Size = new Size(540, 20),
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = TextMuted
            };

            _txtGeminiApiKey = CreateTextBox(Settings.Current.GeminiApiKey, new Point(22, 66), 354);
            _txtGeminiApiKey.UseSystemPasswordChar = true;

            var btnToggleShow = CreateCardButton("Show", new Point(384, 63), new Size(66, 28));
            btnToggleShow.Click += (s, e) =>
            {
                _txtGeminiApiKey.UseSystemPasswordChar = !_txtGeminiApiKey.UseSystemPasswordChar;
                btnToggleShow.Text = _txtGeminiApiKey.UseSystemPasswordChar ? "Show" : "Hide";
            };

            var btnApplyKey = CreatePrimaryButton("Apply Key", new Point(458, 63), new Size(98, 28));
            btnApplyKey.Click += (s, e) =>
            {
                Settings.Current.GeminiApiKey = _txtGeminiApiKey.Text.Trim();
                Settings.Save();
                GeminiPersistenceManager.ApplyGeminiApiKey(Settings.Current.GeminiApiKey, _baseDirectory);
                VmContextManager.SyncAntigravityContext(_baseDirectory, Settings.Current);
                SilentAppInstaller.RemoveBrokenBrowserEnvVar(broadcast: false);
                RefreshGeminiUiState();
                _lblGeminiStatus.Text = string.IsNullOrWhiteSpace(Settings.Current.GeminiApiKey)
                    ? "Cleared GEMINI_API_KEY from settings.json && HKCU\\Environment."
                    : "Saved && injected GEMINI_API_KEY into HKCU\\Environment (new shells see it immediately).";
            };

            _lblGeminiStatus = new Label
            {
                Location = new Point(22, 98),
                Size = new Size(540, 20),
                Font = new Font("Segoe UI", 8.6f, FontStyle.Bold),
                ForeColor = Emerald
            };

            var lblAuthNote = new Label
            {
                Text = "Windows Credential Manager OAuth tokens auto-sync to I:\\...\\Gemini\\wincred-backup.json\n" +
                       "and restore on every new VM boot so Antigravity remembers your login automatically.",
                Location = new Point(22, 122),
                Size = new Size(536, 40),
                Font = new Font("Segoe UI", 8.3f),
                ForeColor = TextMuted
            };

            var lblSec2 = CreateSectionLabel("Persistent Conversations, Login Sync && Portable CLI", new Point(20, 174));

            _lblGeminiJunctionStatus = new Label
            {
                Location = new Point(22, 204),
                Size = new Size(540, 66),
                Font = new Font("Consolas", 8.5f),
                ForeColor = Color.WhiteSmoke
            };

            var btnLaunchCli = CreatePrimaryButton("💻  Launch Antigravity CLI (agy)", new Point(22, 278), new Size(262, 38));
            btnLaunchCli.Click += (s, e) => LaunchAntigravityCli();

            var btnOpenGemini = CreateCardButton("📂  Open Gemini Folder", new Point(296, 278), new Size(260, 38));
            btnOpenGemini.Click += (s, e) => OpenDirectoryInPortableExplorer(GeminiPersistenceManager.GetPersistedGeminiDir(_baseDirectory));

            var btnRepairJunction = CreateCardButton("🔗  Sync Login && .gemini Junction", new Point(22, 326), new Size(262, 38));
            btnRepairJunction.Click += (s, e) =>
            {
                bool ok = GeminiPersistenceManager.SetupGeminiJunction(_baseDirectory);
                int saved = GeminiPersistenceManager.BackupPersistedCredentials(_baseDirectory, forceLog: true);
                RefreshGeminiUiState();
                MessageBox.Show(
                    $"Junction: {(ok ? "ACTIVE" : "Check log")}\nSaved Windows credentials on I:\\: {saved}",
                    "GFN Unchained — Antigravity / Gemini",
                    MessageBoxButtons.OK,
                    ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            };

            var btnSetWaterfox = CreateCardButton("🌐  Set Waterfox Default Browser", new Point(296, 326), new Size(260, 38));
            btnSetWaterfox.Click += (s, e) =>
            {
                DefaultBrowserResult res = SilentAppInstaller.SetWaterfoxAsDefaultBrowser(_baseDirectory);
                if (res == DefaultBrowserResult.AppliedSilently)
                {
                    MessageBox.Show(
                        "Waterfox is now set as the default browser for http, https, .htm, and .html.",
                        "GFN Unchained — Default Browser",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else if (res == DefaultBrowserResult.RegisteredNeedsWindowsSettings)
                {
                    SilentAppInstaller.OpenWindowsDefaultAppsForWaterfox();
                    MessageBox.Show(
                        "Waterfox is registered, but Windows 11 UCPD requires one confirmation click.\n\nWindows Default Apps has been opened — click 'Set default' next to Waterfox.",
                        "GFN Unchained — Default Browser",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        "Waterfox is not installed in PortableApps\\Waterfox yet.",
                        "GFN Unchained — Default Browser",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            };

            var lblBrowserHint = new Label
            {
                Text = "Waterfox is registered for http/https on boot (replaces Microsoft Edge for OAuth links).",
                Location = new Point(22, 372),
                Size = new Size(540, 22),
                Font = new Font("Segoe UI", 8.3f),
                ForeColor = TextMuted
            };

            page.Controls.AddRange(new Control[]
            {
                lblSec1, lblKeyHint, _txtGeminiApiKey, btnToggleShow, btnApplyKey, _lblGeminiStatus, lblAuthNote,
                lblSec2, _lblGeminiJunctionStatus, btnLaunchCli, btnOpenGemini, btnRepairJunction, btnSetWaterfox, lblBrowserHint
            });

            RefreshGeminiUiState();
            return page;
        }

        private void RefreshGeminiUiState()
        {
            if (_lblGeminiStatus == null || _lblGeminiJunctionStatus == null)
                return;

            bool hasKey = !string.IsNullOrWhiteSpace(Settings.Current.GeminiApiKey);
            _lblGeminiStatus.Text = hasKey
                ? "●  GEMINI_API_KEY configured (auto-injected into HKCU\\Environment + settings.json)"
                : "○  No GEMINI_API_KEY set (uses saved Google OAuth keyring login)";
            _lblGeminiStatus.ForeColor = hasKey ? Emerald : TextMuted;

            string linkPath = GeminiPersistenceManager.GetGeminiLinkPath() ?? "%USERPROFILE%\\.gemini";
            string persistedDir = GeminiPersistenceManager.GetPersistedGeminiDir(_baseDirectory);
            bool junctionActive = GeminiPersistenceManager.IsGeminiJunctionActive();
            int savedCreds = GeminiPersistenceManager.GetSavedCredentialCount(_baseDirectory);
            string cliExe = GeminiPersistenceManager.FindAntigravityCliExe(_baseDirectory);

            string junctionLine = junctionActive
                ? $"Junction : ACTIVE  ({linkPath} -> {persistedDir})"
                : $"Junction : NOT LINKED  ({persistedDir})";
            string loginLine = savedCreds > 0
                ? $"Login    : SAVED  ({savedCreds} Windows Credential token(s) backed up on I:\\)"
                : "Login    : Not saved yet (sign in once in agy; auto-synced every 5s)";
            string cliLine = !string.IsNullOrEmpty(cliExe)
                ? $"CLI      : INSTALLED  ({cliExe})"
                : "CLI      : Not downloaded yet (installed automatically via PortableApps)";

            _lblGeminiJunctionStatus.Text = junctionLine + "\n" + loginLine + "\n" + cliLine;
        }

        private void LaunchAntigravityCli()
        {
            try
            {
                Settings.Current.GeminiApiKey = _txtGeminiApiKey.Text.Trim();
                Settings.Save();
                GeminiPersistenceManager.ApplyGeminiApiKey(Settings.Current.GeminiApiKey, _baseDirectory);
                VmContextManager.SyncAntigravityContext(_baseDirectory, Settings.Current);
                SilentAppInstaller.RemoveBrokenBrowserEnvVar(broadcast: false);

                string agyPath = GeminiPersistenceManager.FindAntigravityCliExe(_baseDirectory);
                if (string.IsNullOrEmpty(agyPath))
                {
                    MessageBox.Show(
                        "Antigravity CLI (agy.exe) is not installed yet in PortableApps.\nRestart GFN Unchained or install it from Startup & Apps.",
                        "GFN Unchained — Antigravity CLI",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                string workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
                    workDir = _baseDirectory;

                Process.Start(new ProcessStartInfo
                {
                    FileName = agyPath,
                    WorkingDirectory = workDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not launch Antigravity CLI: {ex.Message}", "GFN Unchained", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private Panel BuildLocalAiPage()
        {
            var page = new Panel();

            var lblHeader = CreateSectionLabel("Local AI (Qwen4 / Qwen3.8 Unrestricted  •  Fast 35B / Heavy 125B  •  Thinking + Vision + MCP)", new Point(18, 4));

            // --- Card 1: Status, Download Progress, Lifecycle & Automation Controls (548 x 156) ---
            var statusCard = CreateMetricCard(new Point(18, 26), new Size(548, 156));

            _lblLocalAiStatus = new Label
            {
                Text = "Checking Local AI installation...",
                Location = new Point(12, 6),
                Size = new Size(328, 17),
                Font = new Font("Segoe UI", 8.7f, FontStyle.Bold),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };

            _lblLocalAiPortBadge = new Label
            {
                Text = $":{Settings.Current.LocalAiPort} API • :{Settings.Current.LocalAiMcpPort} MCP",
                Location = new Point(342, 7),
                Size = new Size(194, 16),
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                ForeColor = Emerald,
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };

            _lblLocalAiProgress = new Label
            {
                Text = $"Storage: {LocalAiManager.GetRootDir(_baseDirectory)}",
                Location = new Point(12, 24),
                Size = new Size(524, 15),
                Font = new Font("Consolas", 7.7f),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };

            _barLocalAiProgress = new DarkProgressBar
            {
                Location = new Point(12, 41),
                Size = new Size(524, 7),
                FillColorOverride = Emerald
            };

            _btnLocalAiInstall = CreatePrimaryButton("⬇ Install", new Point(12, 53), new Size(104, 26));
            _btnLocalAiInstall.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnLocalAiInstall.Click += async (s, e) => await HandleLocalAiInstallClickAsync();

            _btnLocalAiStartStop = CreateCardButton("▶ Start", new Point(122, 53), new Size(104, 26));
            _btnLocalAiStartStop.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnLocalAiStartStop.Click += (s, e) => HandleLocalAiStartStopClick();

            _btnLocalAiOpenChat = CreateCardButton("💬 Open Chat", new Point(232, 53), new Size(134, 26));
            _btnLocalAiOpenChat.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
            _btnLocalAiOpenChat.Click += async (s, e) => await HandleLocalAiOpenChatClickAsync();

            _btnLocalAiOpenDir = CreateCardButton("📂 Dir", new Point(372, 53), new Size(79, 26));
            _btnLocalAiOpenDir.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _btnLocalAiOpenDir.Click += (s, e) => OpenDirectoryInPortableExplorer(LocalAiManager.GetRootDir(_baseDirectory));

            _btnLocalAiOpenLog = CreateCardButton("📜 Log", new Point(457, 53), new Size(79, 26));
            _btnLocalAiOpenLog.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            _btnLocalAiOpenLog.Click += (s, e) => OpenLogViewer(LocalAiManager.GetServerLogPath(_baseDirectory), "Local AI Server Log");

            _chkLocalAiAutoStart = new CheckBox
            {
                Text = "Auto-start Local AI && MCP on boot",
                Checked = Settings.Current.LocalAiAutoStart,
                Location = new Point(12, 85),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.1f)
            };
            _chkLocalAiAutoStart.CheckedChanged += (s, e) => { if (!_suppressLocalAiEvents) SaveLocalAiPreferencesOnly(); };

            _chkLocalAiPcTools = new CheckBox
            {
                Text = "PC Tools (Files && pwsh.exe)",
                Checked = Settings.Current.LocalAiPcToolsEnabled,
                Location = new Point(270, 85),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.1f)
            };
            _chkLocalAiPcTools.CheckedChanged += (s, e) => { if (!_suppressLocalAiEvents) SaveLocalAiPreferencesOnly(); };

            _chkLocalAiDesktopControl = new CheckBox
            {
                Text = "Enable Desktop GUI Control (UI Automation + OCR + Vision fallback)",
                Checked = Settings.Current.LocalAiDesktopControlEnabled,
                Location = new Point(12, 105),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.1f)
            };
            _chkLocalAiDesktopControl.CheckedChanged += (s, e) =>
            {
                if (_suppressLocalAiEvents) return;
                if (_chkLocalAiDesktopControl.Checked)
                    DesktopAutomationEngine.ResetEmergencyStop();
                SaveLocalAiPreferencesOnly();
                UpdateDesktopControlModeUi();
            };

            var lblConfirmMode = new Label
            {
                Text = "Control Mode:",
                Location = new Point(12, 130),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.1f),
                ForeColor = TextMuted
            };

            _cmbLocalAiConfirmMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(98, 126),
                Width = 228,
                BackColor = InputBg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.1f)
            };
            _cmbLocalAiConfirmMode.Items.AddRange(new object[]
            {
                "Confirm sensitive actions (Default)",
                "Full Auto (Unattended)"
            });
            _cmbLocalAiConfirmMode.SelectedIndex = Settings.Current.LocalAiDesktopControlFullAuto ? 1 : 0;
            _cmbLocalAiConfirmMode.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressLocalAiEvents) return;
                if (_cmbLocalAiConfirmMode.SelectedIndex == 1)
                    DesktopAutomationEngine.ResetEmergencyStop();
                SaveLocalAiPreferencesOnly();
                UpdateDesktopControlModeUi();
            };

            _lblLocalAiEmergencyHint = new Label
            {
                Text = "Emergency Stop: Ctrl+Alt+Esc",
                Location = new Point(332, 130),
                Size = new Size(204, 16),
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                ForeColor = Color.FromArgb(251, 191, 36),
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };

            statusCard.Controls.AddRange(new Control[]
            {
                _lblLocalAiStatus, _lblLocalAiPortBadge, _lblLocalAiProgress, _barLocalAiProgress,
                _btnLocalAiInstall, _btnLocalAiStartStop, _btnLocalAiOpenChat, _btnLocalAiOpenDir, _btnLocalAiOpenLog,
                _chkLocalAiAutoStart, _chkLocalAiPcTools, _chkLocalAiDesktopControl,
                lblConfirmMode, _cmbLocalAiConfirmMode, _lblLocalAiEmergencyHint
            });

            // --- Card 2: Model Profile & Runtime Configuration (548 x 176) ---
            var configCard = CreateMetricCard(new Point(18, 186), new Size(548, 176));

            var lblConfigTitle = new Label
            {
                Text = "MODEL PROFILE (ONE ACTIVE AT A TIME  •  THINKING + VISION IN CHERRY STUDIO)",
                Location = new Point(12, 5),
                Size = new Size(524, 15),
                Font = new Font("Segoe UI", 7.6f, FontStyle.Bold),
                ForeColor = Emerald
            };

            var lblProfile = new Label
            {
                Text = "Profile:",
                Location = new Point(12, 26),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                ForeColor = Color.WhiteSmoke
            };

            _cmbLocalAiModelProfile = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(62, 22),
                Width = 474,
                BackColor = InputBg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.1f)
            };
            _cmbLocalAiModelProfile.Items.AddRange(new object[]
            {
                "Fast / Daily — Qwen4-35B-A3B Q8_0 (56 GB • VRAM+PLE • MTP Fast)",
                "Heavy / Smart — Qwen3.8-Flash-Next 125B-A6B (87 GB • VRAM+RAM+PLE)"
            });
            _cmbLocalAiModelProfile.SelectedIndex = LocalAiManager.IsHeavyProfile(Settings.Current.LocalAiModelProfile) ? 1 : 0;
            _cmbLocalAiModelProfile.SelectedIndexChanged += (s, e) =>
            {
                if (_suppressLocalAiEvents) return;
                HandleLocalAiProfileChanged();
            };

            var lblPort = new Label
            {
                Text = "API:",
                Location = new Point(12, 54),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };
            _txtLocalAiPort = CreateTextBox(Settings.Current.LocalAiPort.ToString(CultureInfo.InvariantCulture), new Point(42, 51), 52);
            _txtLocalAiPort.TextChanged += (s, e) => UpdateLocalAiBadgesFromInputs();

            var lblMcpPort = new Label
            {
                Text = "MCP:",
                Location = new Point(102, 54),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };
            _txtLocalAiMcpPort = CreateTextBox(Settings.Current.LocalAiMcpPort.ToString(CultureInfo.InvariantCulture), new Point(138, 51), 52);
            _txtLocalAiMcpPort.TextChanged += (s, e) => UpdateLocalAiBadgesFromInputs();

            var lblCtx = new Label
            {
                Text = "Ctx (-c):",
                Location = new Point(198, 54),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };
            _cmbLocalAiContext = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDown,
                Location = new Point(250, 50),
                Width = 86,
                BackColor = InputBg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _cmbLocalAiContext.Items.AddRange(new object[] { "8192", "16384", "32768", "65536", "131072", "262144", "524288", "1048576" });
            _cmbLocalAiContext.Text = Settings.Current.LocalAiContextSize.ToString(CultureInfo.InvariantCulture);
            _cmbLocalAiContext.TextChanged += (s, e) => UpdateLocalAiBadgesFromInputs();

            var lblNgl = new Label
            {
                Text = "GPU (-ngl):",
                Location = new Point(344, 54),
                AutoSize = true,
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextMuted
            };
            _txtLocalAiGpuLayers = CreateTextBox(Settings.Current.LocalAiGpuLayers.ToString(CultureInfo.InvariantCulture), new Point(414, 51), 46);

            _lblLocalAiFitBadge = new Label
            {
                Text = FormatLocalAiRuntimeBadge(Settings.Current),
                Location = new Point(464, 54),
                Size = new Size(72, 16),
                Font = new Font("Consolas", 8.0f, FontStyle.Bold),
                ForeColor = Emerald,
                TextAlign = ContentAlignment.TopRight,
                UseMnemonic = false
            };

            var lblModelUrl = new Label
            {
                Text = "GGUF Download URL (auto-filled by profile — editable for custom GGUF):",
                Location = new Point(12, 79),
                Size = new Size(524, 15),
                Font = new Font("Segoe UI", 7.9f),
                ForeColor = TextMuted
            };
            _txtLocalAiModelUrl = CreateTextBox(Settings.Current.LocalAiModelUrl, new Point(12, 95), 524);

            var lblModelPath = new Label
            {
                Text = "Local GGUF File Path Override (optional — leave blank to use LocalAI\\models\\):",
                Location = new Point(12, 122),
                Size = new Size(524, 15),
                Font = new Font("Segoe UI", 7.9f),
                ForeColor = TextMuted
            };
            _txtLocalAiModelPath = CreateTextBox(Settings.Current.LocalAiModelPath, new Point(12, 139), 440);

            var btnBrowseGguf = CreateCardButton("Browse...", new Point(460, 136), new Size(76, 26));
            btnBrowseGguf.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
            btnBrowseGguf.Click += (s, e) =>
            {
                using (var dlg = new OpenFileDialog
                {
                    Filter = "GGUF Models (*.gguf)|*.gguf|All files (*.*)|*.*",
                    InitialDirectory = Directory.Exists(LocalAiManager.GetModelsDir(_baseDirectory))
                        ? LocalAiManager.GetModelsDir(_baseDirectory)
                        : _baseDirectory
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        _txtLocalAiModelPath.Text = dlg.FileName;
                        SaveLocalAiPreferencesOnly();
                        TriggerLocalAiStatusRefresh();
                    }
                }
            };

            configCard.Controls.AddRange(new Control[]
            {
                lblConfigTitle,
                lblProfile, _cmbLocalAiModelProfile,
                lblPort, _txtLocalAiPort, lblMcpPort, _txtLocalAiMcpPort,
                lblCtx, _cmbLocalAiContext, lblNgl, _txtLocalAiGpuLayers, _lblLocalAiFitBadge,
                lblModelUrl, _txtLocalAiModelUrl,
                lblModelPath, _txtLocalAiModelPath, btnBrowseGguf
            });

            // --- Card 3: Unrestricted System Prompt (548 x 116) ---
            var promptCard = CreateMetricCard(new Point(18, 368), new Size(548, 116));

            var lblPromptTitle = new Label
            {
                Text = "SYSTEM PROMPT (UNRESTRICTED  •  SYNCED TO CHERRY STUDIO)",
                Location = new Point(12, 6),
                Size = new Size(440, 15),
                Font = new Font("Segoe UI", 7.8f, FontStyle.Bold),
                ForeColor = Emerald
            };

            var btnResetPrompt = CreateCardButton("↺ Default", new Point(460, 4), new Size(76, 21));
            btnResetPrompt.Font = new Font("Segoe UI", 7.7f, FontStyle.Bold);
            btnResetPrompt.Click += (s, e) => _txtLocalAiSystemPrompt.Text = LocalAiManager.DefaultSystemPrompt;

            _txtLocalAiSystemPrompt = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 8.4f),
                Location = new Point(12, 27),
                Size = new Size(524, 62),
                BackColor = InputBg,
                ForeColor = Color.WhiteSmoke,
                BorderStyle = BorderStyle.FixedSingle,
                Text = Settings.Current.LocalAiSystemPrompt ?? string.Empty
            };

            _lblLocalAiApiHint = new Label
            {
                Text = $"Cherry Studio: LocalAI\\chat-data\\  •  API: :{Settings.Current.LocalAiPort}/v1  •  MCP: :{Settings.Current.LocalAiMcpPort}/mcp",
                Location = new Point(12, 94),
                Size = new Size(524, 16),
                Font = new Font("Consolas", 7.7f),
                ForeColor = TextMuted,
                AutoEllipsis = true,
                UseMnemonic = false
            };

            promptCard.Controls.AddRange(new Control[]
            {
                lblPromptTitle, btnResetPrompt, _txtLocalAiSystemPrompt, _lblLocalAiApiHint
            });

            page.Controls.AddRange(new Control[] { lblHeader, statusCard, configCard, promptCard });

            UpdateLocalAiBadgesFromInputs();
            UpdateDesktopControlModeUi();
            ApplyLocalAiState(LocalAiManager.IsInstalled(_baseDirectory, Settings.Current)
                ? (LocalAiManager.IsServerProcessRunning() ? LocalAiServerState.LoadingModel : LocalAiServerState.Stopped)
                : LocalAiServerState.NotInstalled);
            return page;
        }

        private void UpdateDesktopControlModeUi()
        {
            if (_cmbLocalAiConfirmMode == null || _cmbLocalAiConfirmMode.IsDisposed)
                return;

            _cmbLocalAiConfirmMode.Enabled = _chkLocalAiDesktopControl != null && _chkLocalAiDesktopControl.Checked;
            if (_lblLocalAiEmergencyHint != null && !_lblLocalAiEmergencyHint.IsDisposed)
            {
                if (DesktopAutomationEngine.IsEmergencyStopActive)
                {
                    _lblLocalAiEmergencyHint.Text = "STOPPED (Ctrl+Alt+Esc)";
                    _lblLocalAiEmergencyHint.ForeColor = Color.FromArgb(248, 113, 113);
                }
                else
                {
                    _lblLocalAiEmergencyHint.Text = "Emergency Stop: Ctrl+Alt+Esc";
                    _lblLocalAiEmergencyHint.ForeColor = Color.FromArgb(251, 191, 36);
                }
            }
        }

        private void HandleLocalAiProfileChanged()
        {
            if (_localAiInstalling || _cmbLocalAiModelProfile == null || _cmbLocalAiModelProfile.IsDisposed)
                return;

            string selectedProfile = _cmbLocalAiModelProfile.SelectedIndex == 1
                ? LocalAiManager.HeavyModelProfileId
                : LocalAiManager.FastModelProfileId;

            bool wasRunning = LocalAiManager.IsServerProcessRunning();
            LocalAiManager.ApplyModelProfile(Settings.Current, selectedProfile);

            _suppressLocalAiEvents = true;
            try
            {
                if (_txtLocalAiModelUrl != null && !_txtLocalAiModelUrl.IsDisposed)
                    _txtLocalAiModelUrl.Text = Settings.Current.LocalAiModelUrl;
                if (_txtLocalAiModelPath != null && !_txtLocalAiModelPath.IsDisposed)
                    _txtLocalAiModelPath.Text = string.Empty;
            }
            finally
            {
                _suppressLocalAiEvents = false;
            }

            SaveLocalAiPreferencesOnly();

            bool targetInstalled = LocalAiManager.IsInstalled(_baseDirectory, Settings.Current);
            string alias = LocalAiManager.IsHeavyProfile(selectedProfile)
                ? LocalAiManager.HeavyModelAlias
                : LocalAiManager.DefaultModelAlias;

            if (wasRunning && targetInstalled)
            {
                ApplyLocalAiState(LocalAiServerState.LoadingModel);
                if (_lblLocalAiStatus != null && !_lblLocalAiStatus.IsDisposed)
                    _lblLocalAiStatus.Text = $"◐  Switching active model to {alias}...";

                Task.Run(() =>
                {
                    try
                    {
                        LocalAiManager.StopServer(_baseDirectory, Settings.Current.LocalAiMcpPort);
                        LocalAiManager.StartServer(_baseDirectory, Settings.Current);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"Local AI profile switch restart failed: {ex.Message}");
                    }
                    finally
                    {
                        if (!IsDisposed && !Disposing && IsHandleCreated)
                            BeginInvoke((Action)(() => TriggerLocalAiStatusRefresh()));
                    }
                });
                return;
            }

            if (!targetInstalled)
            {
                ApplyLocalAiState(LocalAiServerState.NotInstalled);
            }
            else
            {
                TriggerLocalAiStatusRefresh();
            }
        }

        private void ReloadLocalAiInputsFromSettings()
        {
            if (_chkLocalAiAutoStart == null || _chkLocalAiAutoStart.IsDisposed)
                return;

            _suppressLocalAiEvents = true;
            try
            {
                _chkLocalAiAutoStart.Checked = Settings.Current.LocalAiAutoStart;
                _chkLocalAiPcTools.Checked = Settings.Current.LocalAiPcToolsEnabled;
                _chkLocalAiDesktopControl.Checked = Settings.Current.LocalAiDesktopControlEnabled;
                _cmbLocalAiConfirmMode.SelectedIndex = Settings.Current.LocalAiDesktopControlFullAuto ? 1 : 0;
                if (_cmbLocalAiModelProfile != null && !_cmbLocalAiModelProfile.IsDisposed)
                    _cmbLocalAiModelProfile.SelectedIndex = LocalAiManager.IsHeavyProfile(Settings.Current.LocalAiModelProfile) ? 1 : 0;
                _txtLocalAiPort.Text = Settings.Current.LocalAiPort.ToString(CultureInfo.InvariantCulture);
                _txtLocalAiMcpPort.Text = Settings.Current.LocalAiMcpPort.ToString(CultureInfo.InvariantCulture);
                _cmbLocalAiContext.Text = Settings.Current.LocalAiContextSize.ToString(CultureInfo.InvariantCulture);
                _txtLocalAiGpuLayers.Text = Settings.Current.LocalAiGpuLayers.ToString(CultureInfo.InvariantCulture);
                _txtLocalAiModelUrl.Text = Settings.Current.LocalAiModelUrl ?? LocalAiManager.DefaultModelUrl;
                _txtLocalAiModelPath.Text = Settings.Current.LocalAiModelPath ?? string.Empty;
                _txtLocalAiSystemPrompt.Text = Settings.Current.LocalAiSystemPrompt ?? string.Empty;
            }
            finally
            {
                _suppressLocalAiEvents = false;
            }
            UpdateLocalAiBadgesFromInputs();
            UpdateDesktopControlModeUi();
        }

        private void SaveLocalAiPreferencesOnly()
        {
            if (_chkLocalAiAutoStart == null || _chkLocalAiAutoStart.IsDisposed)
                return;

            Settings.Current.LocalAiAutoStart = _chkLocalAiAutoStart.Checked;
            if (_chkLocalAiPcTools != null && !_chkLocalAiPcTools.IsDisposed)
                Settings.Current.LocalAiPcToolsEnabled = _chkLocalAiPcTools.Checked;
            if (_chkLocalAiDesktopControl != null && !_chkLocalAiDesktopControl.IsDisposed)
                Settings.Current.LocalAiDesktopControlEnabled = _chkLocalAiDesktopControl.Checked;
            if (_cmbLocalAiConfirmMode != null && !_cmbLocalAiConfirmMode.IsDisposed)
                Settings.Current.LocalAiDesktopControlFullAuto = _cmbLocalAiConfirmMode.SelectedIndex == 1;
            if (_cmbLocalAiModelProfile != null && !_cmbLocalAiModelProfile.IsDisposed)
            {
                Settings.Current.LocalAiModelProfile = _cmbLocalAiModelProfile.SelectedIndex == 1
                    ? LocalAiManager.HeavyModelProfileId
                    : LocalAiManager.FastModelProfileId;
            }

            if (int.TryParse(_txtLocalAiPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
                Settings.Current.LocalAiPort = LocalAiManager.ClampPort(port);

            if (_txtLocalAiMcpPort != null &&
                int.TryParse(_txtLocalAiMcpPort.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mcpPort))
                Settings.Current.LocalAiMcpPort = LocalAiManager.ClampMcpPort(mcpPort, Settings.Current.LocalAiPort);

            if (int.TryParse(_cmbLocalAiContext.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ctx))
                Settings.Current.LocalAiContextSize = LocalAiManager.ClampContextSize(ctx);

            if (int.TryParse(_txtLocalAiGpuLayers.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ngl))
                Settings.Current.LocalAiGpuLayers = LocalAiManager.ClampGpuLayers(ngl);

            string modelUrl = _txtLocalAiModelUrl.Text.Trim();
            Settings.Current.LocalAiModelUrl = string.IsNullOrWhiteSpace(modelUrl)
                ? LocalAiManager.GetDefaultModelUrlForProfile(Settings.Current.LocalAiModelProfile)
                : modelUrl;

            if (string.Equals(Settings.Current.LocalAiModelUrl, LocalAiManager.HeavyModelUrl, StringComparison.OrdinalIgnoreCase))
                Settings.Current.LocalAiMmprojUrl = LocalAiManager.HeavyMmprojUrl;
            else if (string.Equals(Settings.Current.LocalAiModelUrl, LocalAiManager.DefaultModelUrl, StringComparison.OrdinalIgnoreCase))
                Settings.Current.LocalAiMmprojUrl = LocalAiManager.DefaultMmprojUrl;

            Settings.Current.LocalAiModelPath = _txtLocalAiModelPath.Text.Trim();
            Settings.Current.LocalAiSystemPrompt = _txtLocalAiSystemPrompt.Text ?? string.Empty;

            Settings.Save();
            LocalAiManager.SaveConfig(_baseDirectory, Settings.Current);
            UpdateLocalAiBadgesFromInputs();
        }

        private static string FormatLocalAiRuntimeBadge(Settings settings, string resolvedModelPath = null)
        {
            if (LocalAiManager.ShouldUseHybridFit(settings, resolvedModelPath))
                return "--fit+PLE";
            if (LocalAiManager.ShouldEnableEmbeddedMtp(settings, resolvedModelPath))
                return "MTP+PLE";
            if (LocalAiManager.ShouldOffloadPleToCpu(settings, resolvedModelPath))
                return "PLE CPU";
            return "-fa on";
        }

        private void UpdateLocalAiBadgesFromInputs()
        {
            if (_lblLocalAiPortBadge == null || _lblLocalAiPortBadge.IsDisposed)
                return;

            int port = int.TryParse(_txtLocalAiPort?.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)
                ? LocalAiManager.ClampPort(p)
                : Settings.Current.LocalAiPort;
            int mcpPort = int.TryParse(_txtLocalAiMcpPort?.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mp)
                ? LocalAiManager.ClampMcpPort(mp, port)
                : LocalAiManager.ClampMcpPort(Settings.Current.LocalAiMcpPort, port);
            int ctx = int.TryParse(_cmbLocalAiContext?.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c)
                ? LocalAiManager.ClampContextSize(c)
                : Settings.Current.LocalAiContextSize;

            string ctxLabel = ctx >= 1024 ? $"{ctx / 1024}K" : $"{ctx}";
            _lblLocalAiPortBadge.Text = $":{port} API • :{mcpPort} MCP • {ctxLabel}";

            if (_lblLocalAiFitBadge != null && !_lblLocalAiFitBadge.IsDisposed)
                _lblLocalAiFitBadge.Text = FormatLocalAiRuntimeBadge(Settings.Current);

            if (_lblLocalAiApiHint != null && !_lblLocalAiApiHint.IsDisposed)
            {
                string installed = LocalAiManager.BuildInstalledProfilesSummary(_baseDirectory);
                _lblLocalAiApiHint.Text = $"Saved on I:\\: {installed}  •  API: :{port}/v1  •  MCP: :{mcpPort}/mcp";
            }
        }

        private void TriggerLocalAiStatusRefresh()
        {
            if (IsDisposed || Disposing || !IsHandleCreated || _localAiInstalling)
                return;

            if (Interlocked.CompareExchange(ref _localAiStatusRefreshInFlight, 1, 0) != 0)
                return;

            CancellationToken ct = _formCts.Token;
            Task.Run(async () =>
            {
                try
                {
                    LocalAiServerState state = await LocalAiManager.GetServerStateAsync(_baseDirectory, Settings.Current, ct);
                    LocalAiConfig diskCfg = LocalAiManager.LoadConfig(_baseDirectory);
                    if (ct.IsCancellationRequested || IsDisposed || Disposing || !IsHandleCreated)
                        return;

                    BeginInvoke((Action)(() =>
                    {
                        if (!IsDisposed && !Disposing && !_localAiInstalling)
                        {
                            // Reflect external Ctrl+Alt+Esc Emergency Stop disabling Full Auto
                            if (diskCfg != null && diskCfg.DesktopControlFullAuto != Settings.Current.LocalAiDesktopControlFullAuto)
                            {
                                Settings.Current.LocalAiDesktopControlFullAuto = diskCfg.DesktopControlFullAuto;
                                _suppressLocalAiEvents = true;
                                try
                                {
                                    if (_cmbLocalAiConfirmMode != null && !_cmbLocalAiConfirmMode.IsDisposed)
                                        _cmbLocalAiConfirmMode.SelectedIndex = diskCfg.DesktopControlFullAuto ? 1 : 0;
                                }
                                finally
                                {
                                    _suppressLocalAiEvents = false;
                                }
                            }
                            UpdateDesktopControlModeUi();
                            ApplyLocalAiState(state);
                        }
                    }));
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _localAiStatusRefreshInFlight, 0);
                }
            }, ct);
        }

        private void ApplyLocalAiState(LocalAiServerState state)
        {
            _lastLocalAiState = state;
            if (_lblLocalAiStatus == null || _lblLocalAiStatus.IsDisposed)
                return;

            int port = LocalAiManager.ClampPort(Settings.Current.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(Settings.Current.LocalAiMcpPort, port);
            string resolvedModel = LocalAiManager.ResolveModelPath(_baseDirectory, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl);
            string modelName = Path.GetFileName(resolvedModel);
            string activeAlias = LocalAiManager.DeriveModelAlias(resolvedModel);
            bool isHeavy = LocalAiManager.ShouldUseHybridFit(Settings.Current, resolvedModel);
            bool chatAppReady = CherryStudioConfigurator.IsChatAppInstalled(_baseDirectory);
            bool visionReady = LocalAiManager.IsVisionProjectorPresent(_baseDirectory, Settings.Current);
            string installedSummary = LocalAiManager.BuildInstalledProfilesSummary(_baseDirectory);

            string modeLabel = !Settings.Current.LocalAiDesktopControlEnabled
                ? "GUI OFF"
                : (Settings.Current.LocalAiDesktopControlFullAuto ? "GUI FULL AUTO" : "GUI Confirm");

            switch (state)
            {
                case LocalAiServerState.NotInstalled:
                    _lblLocalAiStatus.Text = isHeavy
                        ? "○  Heavy 125B Not Downloaded  •  Click Install (keeps Qwen4)"
                        : "○  Not Installed  •  Click Install for Qwen4-35B-A3B + Cherry Studio";
                    _lblLocalAiStatus.ForeColor = TextMuted;
                    _lblLocalAiProgress.Text = isHeavy
                        ? $"Heavy Qwen3.8-Flash-Next 125B-A6B (~88.1 GB, 3 shards) • Saved on I:\\: {installedSummary}"
                        : $"Fast Qwen4-35B-A3B Q8_0 + Engram + Cherry Studio (~56.7 GB) • Saved on I:\\: {installedSummary}";
                    _barLocalAiProgress.Value = 0;
                    _btnLocalAiInstall.Text = isHeavy ? "⬇ Install 125B" : "⬇ Install";
                    _btnLocalAiStartStop.Text = "▶ Start";
                    _btnLocalAiStartStop.Enabled = false;
                    _btnLocalAiOpenChat.Enabled = chatAppReady;
                    break;

                case LocalAiServerState.Stopped:
                    _lblLocalAiStatus.Text = chatAppReady
                        ? $"○  Stopped  •  Active: {activeAlias}"
                        : "○  Cherry Studio missing  •  Click Install to finish setup";
                    _lblLocalAiStatus.ForeColor = Color.FromArgb(251, 191, 36);
                    _lblLocalAiProgress.Text = $"Saved: {installedSummary}  •  {(isHeavy ? "VRAM+RAM+PLE (--fit on)" : "VRAM + PLE + MTP")}  •  Vision {(visionReady ? "Built-in" : "OCR")}";
                    _barLocalAiProgress.Value = 100;
                    _btnLocalAiInstall.Text = chatAppReady ? "🔄 Verify" : "⬇ Install";
                    _btnLocalAiStartStop.Text = "▶ Start";
                    _btnLocalAiStartStop.Enabled = true;
                    _btnLocalAiOpenChat.Enabled = chatAppReady;
                    break;

                case LocalAiServerState.LoadingModel:
                    _lblLocalAiStatus.Text = $"◐  Loading {activeAlias} into {(isHeavy ? "VRAM+RAM" : "VRAM")}...  •  :{port}";
                    _lblLocalAiStatus.ForeColor = Color.FromArgb(251, 191, 36);
                    _lblLocalAiProgress.Text = $"llama-server.exe (:{port}) + MCP (:{mcpPort}) starting ({FormatLocalAiRuntimeBadge(Settings.Current, resolvedModel)} -c {Settings.Current.LocalAiContextSize})...";
                    _barLocalAiProgress.Value = 100;
                    _btnLocalAiInstall.Text = "🔄 Verify";
                    _btnLocalAiStartStop.Text = "■ Stop";
                    _btnLocalAiStartStop.Enabled = true;
                    _btnLocalAiOpenChat.Enabled = chatAppReady;
                    break;

                case LocalAiServerState.Ready:
                    _lblLocalAiStatus.Text = $"●  Running {activeAlias}  •  API :{port}/v1  •  MCP :{mcpPort}";
                    _lblLocalAiStatus.ForeColor = Emerald;
                    _lblLocalAiProgress.Text = $"Loaded: {modelName}  •  {modeLabel}  •  Saved: {installedSummary}";
                    _barLocalAiProgress.Value = 100;
                    _btnLocalAiInstall.Text = "🔄 Verify";
                    _btnLocalAiStartStop.Text = "■ Stop";
                    _btnLocalAiStartStop.Enabled = true;
                    _btnLocalAiOpenChat.Enabled = chatAppReady;
                    break;
            }
            UpdateLocalAiBadgesFromInputs();
        }

        private async Task HandleLocalAiInstallClickAsync()
        {
            if (_localAiInstalling)
            {
                try { _localAiInstallCts?.Cancel(); } catch { }
                return;
            }

            await RunLocalAiInstallFlowAsync(skipConfirmation: false, restartIfWasRunning: false);
        }

        private async Task RunLocalAiInstallFlowAsync(bool skipConfirmation, bool restartIfWasRunning)
        {
            SaveLocalAiPreferencesOnly();

            if (!skipConfirmation)
            {
                bool alreadyInstalled = LocalAiManager.IsInstalled(_baseDirectory, Settings.Current);
                string targetModel = LocalAiManager.ResolveModelPath(_baseDirectory, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl);
                bool isHeavy = LocalAiManager.ShouldUseHybridFit(Settings.Current, targetModel);
                string sizeSummary = isHeavy
                    ? $"Huihui-Qwen3.8-Flash-Next 125B-A6B UD-IQ4_XS (3 shards, ~87.3 GB, VRAM+RAM+PLE) + Vision mmproj (~0.85 GB)"
                    : $"Qwen4-35B-A3B Q8_0 (2 shards: 35.6 GB LLM+MTP + 20.3 GB Engram/PLE) + Vision mmproj (~0.84 GB)";
                string confirmMsg = alreadyInstalled
                    ? $"Verify/update llama.cpp b13269 CUDA 12.4, portable Cherry Studio, and active model ({Path.GetFileName(targetModel)}) in:\n{LocalAiManager.GetRootDir(_baseDirectory)}\n\nExisting up-to-date files (including both Qwen4 and 125B profiles) will be kept."
                    : $"Download and install {(isHeavy ? "Heavy Qwen3.8-Flash-Next 125B-A6B" : "Fast Qwen4-35B-A3B Q8_0")}:\n• llama.cpp b13269 CUDA 12.4 portable & Cherry Studio (reused if already up to date)\n• {sizeSummary}\n\nBoth Fast Qwen4-35B and Heavy Qwen3.8-125B are preserved on I:\\ — only one runs at a time.\nAll downloads support resume if cancelled.";

                DialogResult confirm = MessageBox.Show(
                    confirmMsg,
                    "GFN Unchained — Install Local AI",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (confirm != DialogResult.Yes)
                    return;
            }

            _localAiInstalling = true;
            _localAiInstallCts?.Dispose();
            _localAiInstallCts = CancellationTokenSource.CreateLinkedTokenSource(_formCts.Token);

            _btnLocalAiInstall.Text = "✖ Cancel";
            _btnLocalAiStartStop.Enabled = false;
            _btnLocalAiOpenChat.Enabled = false;
            _lblLocalAiStatus.Text = "⬇  Installing Local AI & Cherry Studio...";
            _lblLocalAiStatus.ForeColor = Emerald;
            _lblLocalAiProgress.Text = "Preparing download...";
            _barLocalAiProgress.Value = 0;

            var progress = new Progress<LocalAiInstallProgress>(p =>
            {
                if (IsDisposed || Disposing || _lblLocalAiProgress == null || _lblLocalAiProgress.IsDisposed)
                    return;

                _lblLocalAiStatus.Text = $"⬇  Step {p.StageIndex}/{p.TotalStages}: {p.Stage}";
                _lblLocalAiProgress.Text = p.Message;
                _barLocalAiProgress.Value = p.Percent;
            });

            try
            {
                await LocalAiManager.InstallAsync(
                    _baseDirectory,
                    Settings.Current,
                    progress,
                    _localAiInstallCts.Token);

                if (restartIfWasRunning && LocalAiManager.IsInstalled(_baseDirectory, Settings.Current))
                {
                    LocalAiManager.StartServer(_baseDirectory, Settings.Current);
                }

                if (!IsDisposed && !Disposing)
                {
                    string installedAlias = LocalAiManager.DeriveModelAlias(
                        LocalAiManager.ResolveModelPath(_baseDirectory, Settings.Current.LocalAiModelPath, Settings.Current.LocalAiModelUrl));
                    MessageBox.Show(
                        $"Local AI ({installedAlias} Unrestricted + Thinking + Vision) & Cherry Studio ready!\n\nSwitch between Fast Qwen4-35B and Heavy Qwen3.8-125B anytime from the Model Profile dropdown (one runs at a time), and pick Thinking Mode (Off / Low / Medium / High) per chat inside Cherry Studio.\nChats & settings persist in I:\\Apps\\GFNUnchained\\LocalAI\\chat-data\\.",
                        "GFN Unchained — Local AI",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing)
                    _lblLocalAiProgress.Text = "Installation cancelled (partial downloads kept for resume).";
            }
            catch (Exception ex)
            {
                Logger.Error($"Local AI installation failed: {ex.Message}");
                if (!IsDisposed && !Disposing)
                {
                    _lblLocalAiProgress.Text = $"Install failed: {ex.Message}";
                    MessageBox.Show($"Local AI installation failed:\n{ex.Message}", "GFN Unchained — Local AI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _localAiInstalling = false;
                if (!IsDisposed && !Disposing)
                {
                    _btnLocalAiInstall.Enabled = true;
                    TriggerLocalAiStatusRefresh();
                }
            }
        }

        private void HandleLocalAiStartStopClick()
        {
            if (_localAiInstalling)
                return;

            SaveLocalAiPreferencesOnly();
            int mcpPort = LocalAiManager.ClampMcpPort(Settings.Current.LocalAiMcpPort, Settings.Current.LocalAiPort);

            if (_lastLocalAiState == LocalAiServerState.Ready ||
                _lastLocalAiState == LocalAiServerState.LoadingModel ||
                LocalAiManager.IsServerProcessRunning())
            {
                LocalAiManager.StopServer(_baseDirectory, mcpPort);
                ApplyLocalAiState(LocalAiServerState.Stopped);
                return;
            }

            try
            {
                LocalAiManager.StartServer(_baseDirectory, Settings.Current);
                ApplyLocalAiState(LocalAiServerState.LoadingModel);
                TriggerLocalAiStatusRefresh();
            }
            catch (Exception ex)
            {
                Logger.Error($"Could not start Local AI server: {ex.Message}");
                MessageBox.Show($"Could not start Local AI server:\n{ex.Message}", "GFN Unchained — Local AI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private async Task HandleLocalAiOpenChatClickAsync()
        {
            if (_localAiInstalling)
                return;

            SaveLocalAiPreferencesOnly();
            int llamaPort = LocalAiManager.ClampPort(Settings.Current.LocalAiPort);
            int mcpPort = LocalAiManager.ClampMcpPort(Settings.Current.LocalAiMcpPort, llamaPort);

            try
            {
                if (!LocalAiManager.IsServerProcessRunning() &&
                    !string.IsNullOrEmpty(LocalAiManager.FindLlamaServerExe(_baseDirectory)) &&
                    LocalAiManager.IsModelPresent(_baseDirectory, Settings.Current))
                {
                    LocalAiManager.StartServer(_baseDirectory, Settings.Current);
                    ApplyLocalAiState(LocalAiServerState.LoadingModel);
                    await LocalAiManager.WaitForPortListeningAsync(mcpPort, TimeSpan.FromSeconds(4), _formCts.Token);
                }
                else
                {
                    LocalAiManager.EnsureMcpServerStarted(_baseDirectory, Settings.Current);
                    await LocalAiManager.WaitForPortListeningAsync(mcpPort, TimeSpan.FromSeconds(3), _formCts.Token);
                }

                CherryStudioConfigurator.LaunchChatApp(_baseDirectory, Settings.Current);
                TriggerLocalAiStatusRefresh();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open Cherry Studio:\n{ex.Message}", "GFN Unchained — Local AI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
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
            Settings.Current.GeminiApiKey = _txtGeminiApiKey.Text.Trim();
            SaveCloudPreferencesOnly();
            SaveLocalAiPreferencesOnly();

            GeminiPersistenceManager.ApplyGeminiApiKey(Settings.Current.GeminiApiKey, _baseDirectory);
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

        private sealed class DarkProgressBar : Control
        {
            private double _value;

            public Color? FillColorOverride { get; set; }

            public double Value
            {
                get => _value;
                set
                {
                    double clamped = SystemMonitor.ClampPercent(value);
                    if (Math.Abs(_value - clamped) < 0.05)
                        return;
                    _value = clamped;
                    Invalidate();
                }
            }

            public DarkProgressBar()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = InputBg;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Rectangle bounds = ClientRectangle;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return;

                using (var bgBrush = new SolidBrush(InputBg))
                {
                    e.Graphics.FillRectangle(bgBrush, bounds);
                }

                int innerWidth = Math.Max(0, bounds.Width - 2);
                int fillWidth = (int)Math.Round(innerWidth * (_value / 100.0));
                if (fillWidth > 0 && bounds.Height > 2)
                {
                    Color fillColor = FillColorOverride ?? GetUsageColor(_value);
                    using (var fillBrush = new SolidBrush(fillColor))
                    {
                        e.Graphics.FillRectangle(fillBrush, 1, 1, fillWidth, bounds.Height - 2);
                    }
                }

                using (var borderPen = new Pen(Color.FromArgb(45, 58, 76), 1))
                {
                    e.Graphics.DrawRectangle(borderPen, 0, 0, bounds.Width - 1, bounds.Height - 1);
                }
            }
        }

        private sealed class TopProcessesView : Control
        {
            private static readonly Color RowAltBg = Color.FromArgb(19, 26, 36);
            private readonly Font _rowFont = new Font("Consolas", 8f);
            private List<ProcessResourceInfo> _items = new List<ProcessResourceInfo>();
            private bool _hasSample;

            public TopProcessesView()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = InputBg;
            }

            public void SetProcesses(List<ProcessResourceInfo> items)
            {
                _hasSample = true;
                _items = items ?? new List<ProcessResourceInfo>();
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Rectangle bounds = ClientRectangle;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return;

                using (var bgBrush = new SolidBrush(InputBg))
                {
                    e.Graphics.FillRectangle(bgBrush, bounds);
                }

                if (!_hasSample)
                {
                    TextRenderer.DrawText(
                        e.Graphics,
                        "Sampling live processes...",
                        _rowFont,
                        new Rectangle(8, 0, bounds.Width - 16, bounds.Height),
                        TextMuted,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                    return;
                }

                if (_items.Count == 0)
                {
                    TextRenderer.DrawText(
                        e.Graphics,
                        "No active user processes reported.",
                        _rowFont,
                        new Rectangle(8, 0, bounds.Width - 16, bounds.Height),
                        TextMuted,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                    return;
                }

                int maxRows = Math.Min(5, _items.Count);
                int rowHeight = Math.Max(14, (bounds.Height - 2) / 5);
                int ramColWidth = 76;
                int cpuColWidth = 58;
                int rightPad = 8;
                int ramX = bounds.Width - rightPad - ramColWidth;
                int cpuX = ramX - cpuColWidth - 6;
                int nameWidth = Math.Max(60, cpuX - 14);

                for (int i = 0; i < maxRows; i++)
                {
                    ProcessResourceInfo p = _items[i];
                    int y = 1 + i * rowHeight;

                    if (i % 2 == 1)
                    {
                        using (var altBrush = new SolidBrush(RowAltBg))
                        {
                            e.Graphics.FillRectangle(altBrush, 1, y, bounds.Width - 2, rowHeight);
                        }
                    }

                    TextRenderer.DrawText(
                        e.Graphics,
                        p.DisplayName,
                        _rowFont,
                        new Rectangle(8, y, nameWidth, rowHeight),
                        Color.WhiteSmoke,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                    string cpuText = string.Format(CultureInfo.InvariantCulture, "{0:F1}%", p.CpuPercent);
                    Color cpuColor = p.CpuPercent >= 25.0 ? GetUsageColor(Math.Min(100.0, p.CpuPercent * 2.0)) : (p.CpuPercent >= 1.0 ? Emerald : TextMuted);
                    TextRenderer.DrawText(
                        e.Graphics,
                        cpuText,
                        _rowFont,
                        new Rectangle(cpuX, y, cpuColWidth, rowHeight),
                        cpuColor,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix);

                    string ramText = SystemMonitor.FormatBytesCompact(p.MemoryBytes);
                    TextRenderer.DrawText(
                        e.Graphics,
                        ramText,
                        _rowFont,
                        new Rectangle(ramX, y, ramColWidth, rowHeight),
                        Color.FromArgb(203, 213, 225),
                        TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPrefix);
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _rowFont.Dispose();
                }
                base.Dispose(disposing);
            }
        }
    }
}
