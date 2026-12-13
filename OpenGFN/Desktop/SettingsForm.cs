using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using OpenGFN.Core;
using OpenGFN.Persistence;
using OpenGFN.Steam;

namespace OpenGFN.Desktop
{
    internal sealed class SettingsForm : Form
    {
        private readonly string _baseDirectory;
        private readonly CheckBox _chkSteam64;
        private readonly CheckBox _chkSteamInput;
        private readonly CheckBox _chkHotkeys;
        private readonly CheckBox _chkDotNet;
        private readonly CheckBox _chkNvapi;
        private readonly CheckBox _chkJumpIntoAction;
        private readonly TextBox _txtJumpTarget;
        private readonly CheckBox _chkBingWallpaper;
        private readonly TextBox _txtWallpaperPath;
        private readonly CheckBox _chkStartupBatch;
        private readonly TextBox _txtBatchContent;

        public SettingsForm(string baseDirectory)
        {
            _baseDirectory = baseDirectory;
            Text = "OpenGFN Settings";
            Size = new Size(600, 680);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(24, 24, 28);
            ForeColor = Color.WhiteSmoke;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            var lblTitle = new Label
            {
                Text = "OpenGFN Session & Startup Settings",
                Font = new Font("Segoe UI", 14, FontStyle.Bold),
                Location = new Point(20, 16),
                AutoSize = true
            };

            _chkSteam64 = new CheckBox
            {
                Text = "64-bit Steam / SalsaSteam (for CS2, Deadlock, Denuvo — applies next session)",
                Checked = Settings.Current.Steam64Enabled,
                Location = new Point(22, 56),
                AutoSize = true
            };

            _chkSteamInput = new CheckBox
            {
                Text = "Enable Steam Input for Gamepads (applies next session)",
                Checked = Settings.Current.SteamInputEnabled,
                Location = new Point(22, 84),
                AutoSize = true
            };

            _chkHotkeys = new CheckBox
            {
                Text = "Session Hotkeys (Ctrl+F4 Close, Ctrl+L Desktop, Ctrl+Tab Switch, Ctrl+Win Start)",
                Checked = Settings.Current.SessionHotkeysEnabled,
                Location = new Point(22, 112),
                AutoSize = true
            };

            _chkDotNet = new CheckBox
            {
                Text = "Auto-install .NET 6–10 WindowsDesktop & ASP.NET Runtimes",
                Checked = Settings.Current.InstallDotNetRuntimes,
                Location = new Point(22, 140),
                AutoSize = true
            };

            _chkNvapi = new CheckBox
            {
                Text = "NVAPI GPU Profile: Prefer Maximum Performance",
                Checked = Settings.Current.EnableNvapiMaxPerf,
                Location = new Point(22, 168),
                AutoSize = true
            };

            _chkJumpIntoAction = new CheckBox
            {
                Text = "Jump Into Action (auto-launch Steam AppID, steam://run/<id>, or .exe path):",
                Checked = Settings.Current.JumpIntoActionEnabled,
                Location = new Point(22, 204),
                AutoSize = true
            };

            _txtJumpTarget = new TextBox
            {
                Text = Settings.Current.JumpIntoActionTarget ?? string.Empty,
                Location = new Point(22, 230),
                Width = 536,
                BackColor = Color.FromArgb(38, 38, 44),
                ForeColor = Color.White
            };

            _chkBingWallpaper = new CheckBox
            {
                Text = "Use UHD Bing Wallpaper of the Day",
                Checked = Settings.Current.BingWallpaper,
                Location = new Point(22, 268),
                AutoSize = true
            };

            var lblWall = new Label
            {
                Text = "Custom Wallpaper Path (.jpg / .jpeg / .png / .bmp):",
                Location = new Point(22, 296),
                AutoSize = true
            };

            _txtWallpaperPath = new TextBox
            {
                Text = Settings.Current.CustomWallpaperPath ?? string.Empty,
                Location = new Point(22, 318),
                Width = 360,
                BackColor = Color.FromArgb(38, 38, 44),
                ForeColor = Color.White
            };

            var btnBrowseWall = new Button
            {
                Text = "Browse...",
                Location = new Point(390, 316),
                Width = 80,
                FlatStyle = FlatStyle.Flat
            };
            btnBrowseWall.Click += (s, e) =>
            {
                using (var dlg = new OpenFileDialog
                {
                    Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp)|*.jpg;*.jpeg;*.png;*.bmp|All files (*.*)|*.*"
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                        _txtWallpaperPath.Text = dlg.FileName;
                }
            };

            var btnApplyWall = new Button
            {
                Text = "Apply",
                Location = new Point(478, 316),
                Width = 80,
                FlatStyle = FlatStyle.Flat
            };
            btnApplyWall.Click += async (s, e) =>
            {
                SaveSettings();
                await DesktopManager.ApplyWallpaperAsync(_baseDirectory);
            };

            _chkStartupBatch = new CheckBox
            {
                Text = "Run Startup Batch Script (I:\\Apps\\OpenGFN\\StartupBatch.bat)",
                Checked = Settings.Current.RunStartupBatch,
                Location = new Point(22, 358),
                AutoSize = true
            };

            StartupRunner.EnsureBatchExists(_baseDirectory);
            string batchPath = StartupRunner.GetBatchPath(_baseDirectory);

            _txtBatchContent = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9.5f),
                Location = new Point(22, 386),
                Size = new Size(536, 175),
                BackColor = Color.FromArgb(32, 32, 38),
                ForeColor = Color.LightGreen,
                Text = File.Exists(batchPath) ? File.ReadAllText(batchPath) : string.Empty
            };

            var btnOpenDir = new Button
            {
                Text = "Open OpenGFN Folder",
                Location = new Point(22, 580),
                Width = 170,
                Height = 36,
                FlatStyle = FlatStyle.Flat
            };
            btnOpenDir.Click += (s, e) =>
            {
                SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{_baseDirectory}\""
                });
            };

            var btnOpenLog = new Button
            {
                Text = "View Session Log",
                Location = new Point(202, 580),
                Width = 150,
                Height = 36,
                FlatStyle = FlatStyle.Flat
            };
            btnOpenLog.Click += (s, e) =>
            {
                string logPath = Logger.LogFilePath;
                if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
                {
                    SteamDetach.StartClean(new ProcessStartInfo
                    {
                        FileName = "notepad.exe",
                        Arguments = $"\"{logPath}\""
                    });
                }
            };

            var btnSave = new Button
            {
                Text = "Save & Close",
                Location = new Point(408, 580),
                Width = 150,
                Height = 36,
                BackColor = Color.FromArgb(46, 139, 87),
                FlatStyle = FlatStyle.Flat
            };
            btnSave.Click += (s, e) =>
            {
                SaveSettings();
                Close();
            };

            Controls.AddRange(new Control[]
            {
                lblTitle,
                _chkSteam64,
                _chkSteamInput,
                _chkHotkeys,
                _chkDotNet,
                _chkNvapi,
                _chkJumpIntoAction,
                _txtJumpTarget,
                _chkBingWallpaper,
                lblWall,
                _txtWallpaperPath,
                btnBrowseWall,
                btnApplyWall,
                _chkStartupBatch,
                _txtBatchContent,
                btnOpenDir,
                btnOpenLog,
                btnSave
            });
        }

        private void SaveSettings()
        {
            Settings.Current.Steam64Enabled = _chkSteam64.Checked;
            Settings.Current.SteamInputEnabled = _chkSteamInput.Checked;
            Settings.Current.SessionHotkeysEnabled = _chkHotkeys.Checked;
            Settings.Current.InstallDotNetRuntimes = _chkDotNet.Checked;
            Settings.Current.EnableNvapiMaxPerf = _chkNvapi.Checked;
            Settings.Current.JumpIntoActionEnabled = _chkJumpIntoAction.Checked;
            Settings.Current.JumpIntoActionTarget = _txtJumpTarget.Text.Trim();
            Settings.Current.BingWallpaper = _chkBingWallpaper.Checked;
            Settings.Current.CustomWallpaperPath = _txtWallpaperPath.Text.Trim();
            Settings.Current.RunStartupBatch = _chkStartupBatch.Checked;
            Settings.Save();

            SteamManager.ApplySteamInputPreference(Settings.Current.SteamInputEnabled);

            try
            {
                File.WriteAllText(StartupRunner.GetBatchPath(_baseDirectory), _txtBatchContent.Text);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save StartupBatch.bat: {ex.Message}", "OpenGFN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
