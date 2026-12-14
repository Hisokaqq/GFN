using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
#if NETFRAMEWORK
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Automation;
using System.Windows.Forms;
#endif
using OpenGFN.Core;
using OpenGFN.Steam;

namespace OpenGFN.AI
{
    internal sealed class ScreenBounds
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int CenterX => X + (Width / 2);
        public int CenterY => Y + (Height / 2);

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["x"] = X,
            ["y"] = Y,
            ["width"] = Width,
            ["height"] = Height,
            ["centerX"] = CenterX,
            ["centerY"] = CenterY
        };
    }

    internal sealed class DesktopWindowInfo
    {
        public long Hwnd { get; set; }
        public string HwndHex => "0x" + Hwnd.ToString("X", CultureInfo.InvariantCulture);
        public string Title { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public int Pid { get; set; }
        public string ClassName { get; set; } = string.Empty;
        public ScreenBounds Bounds { get; set; } = new ScreenBounds();
        public bool IsMinimized { get; set; }
        public bool IsForeground { get; set; }

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["hwnd"] = HwndHex,
            ["title"] = Title,
            ["processName"] = ProcessName,
            ["pid"] = Pid,
            ["className"] = ClassName,
            ["bounds"] = Bounds.ToDictionary(),
            ["isMinimized"] = IsMinimized,
            ["isForeground"] = IsForeground
        };
    }

    internal sealed class UiElementNode
    {
        public string Name { get; set; } = string.Empty;
        public string ControlType { get; set; } = string.Empty;
        public string AutomationId { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public int Depth { get; set; }
        public ScreenBounds Bounds { get; set; } = new ScreenBounds();

        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object>
            {
                ["name"] = Name,
                ["controlType"] = ControlType,
                ["isEnabled"] = IsEnabled,
                ["depth"] = Depth,
                ["bounds"] = Bounds.ToDictionary()
            };
            if (!string.IsNullOrEmpty(AutomationId))
                dict["automationId"] = AutomationId;
            if (!string.IsNullOrEmpty(Value))
                dict["value"] = Value;
            return dict;
        }
    }

    internal sealed class OcrTextBlock
    {
        public string Text { get; set; } = string.Empty;
        public ScreenBounds Bounds { get; set; } = new ScreenBounds();

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["text"] = Text,
            ["x"] = Bounds.X,
            ["y"] = Bounds.Y,
            ["width"] = Bounds.Width,
            ["height"] = Bounds.Height,
            ["centerX"] = Bounds.CenterX,
            ["centerY"] = Bounds.CenterY
        };
    }

    internal sealed class OcrCaptureResult
    {
        public bool Available { get; set; }
        public string Engine { get; set; } = "Windows.Media.Ocr";
        public string Error { get; set; } = string.Empty;
        public ScreenBounds CaptureBounds { get; set; } = new ScreenBounds();
        public List<OcrTextBlock> Blocks { get; set; } = new List<OcrTextBlock>();

        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object>
            {
                ["available"] = Available,
                ["engine"] = Engine,
                ["captureBounds"] = CaptureBounds.ToDictionary(),
                ["textCount"] = Blocks.Count,
                ["blocks"] = Blocks.Select(b => (object)b.ToDictionary()).ToList()
            };
            if (!string.IsNullOrEmpty(Error))
                dict["error"] = Error;
            return dict;
        }
    }

    internal sealed class VisionElement
    {
        public string Label { get; set; } = string.Empty;
        public string Type { get; set; } = "element";
        public int X { get; set; }
        public int Y { get; set; }

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["label"] = Label,
            ["type"] = Type,
            ["x"] = X,
            ["y"] = Y
        };
    }

    internal sealed class VisionInspectResult
    {
        public bool Available { get; set; }
        public string Model { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public ScreenBounds CaptureBounds { get; set; } = new ScreenBounds();
        public List<VisionElement> Elements { get; set; } = new List<VisionElement>();

        public Dictionary<string, object> ToDictionary()
        {
            var dict = new Dictionary<string, object>
            {
                ["available"] = Available,
                ["model"] = Model,
                ["captureBounds"] = CaptureBounds.ToDictionary(),
                ["summary"] = Summary,
                ["elements"] = Elements.Select(e => (object)e.ToDictionary()).ToList()
            };
            if (!string.IsNullOrEmpty(Error))
                dict["error"] = Error;
            return dict;
        }
    }

    internal sealed class SensitiveActionPrompt
    {
        public string ToolName { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string Details { get; set; } = string.Empty;
    }

    internal enum ActionConfirmationOutcome
    {
        Allowed,
        AllowedAndEnableFullAuto,
        Denied,
        EmergencyStopped
    }

    /// <summary>
    /// Full Windows Desktop GUI automation engine (pure .NET 4.8, zero NuGet):
    /// - UI Automation (System.Windows.Automation / UIAutomationClient)
    /// - Mouse & keyboard input (user32.dll SetCursorPos + SendInput)
    /// - 2-tier visual fallback: Tier 1 (Windows.Media.Ocr, instant, 0 VRAM) + Tier 2 (portable Qwen2.5-VL GGUF via llama-mtmd-cli)
    /// - Sensitive-action confirmation gate ("Confirm sensitive actions" default vs "Full Auto")
    /// - Global Emergency Stop hotkey (Ctrl+Alt+Esc) with cross-process signaling.
    /// </summary>
    internal static class DesktopAutomationEngine
    {
        public const string EmergencyStopEventName = @"Local\GFNUnchained_AiEmergencyStop";

        private static readonly object EmergencyGate = new object();
        private static volatile bool _emergencyStopActive;
        private static DateTime _lastEmergencyStopUtc = DateTime.MinValue;
        private static CancellationTokenSource _activeRunCts = new CancellationTokenSource();

        // Injectable delegates for deterministic cross-platform unit tests
        internal static Func<SensitiveActionPrompt, ActionConfirmationOutcome> ConfirmationHandlerOverride { get; set; }
        internal static Func<string, ScreenBounds, CancellationToken, Task<OcrCaptureResult>> OcrHandlerOverride { get; set; }
        internal static Func<string, ScreenBounds, string, CancellationToken, Task<VisionInspectResult>> VisionHandlerOverride { get; set; }

        public static bool IsEmergencyStopActive => _emergencyStopActive;
        public static DateTime LastEmergencyStopUtc => _lastEmergencyStopUtc;

        /// <summary>
        /// Globally halts any ongoing GUI automation, signals cross-process listeners, and immediately
        /// disables Full Auto in Settings + LocalAI\config.json (triggered by Ctrl+Alt+Esc).
        /// </summary>
        public static void TriggerEmergencyStop(string baseDirectory = null)
        {
            lock (EmergencyGate)
            {
                _emergencyStopActive = true;
                _lastEmergencyStopUtc = DateTime.UtcNow;

                try { _activeRunCts.Cancel(); } catch { }
                try { _activeRunCts.Dispose(); } catch { }
                _activeRunCts = new CancellationTokenSource();
            }

            // Signal cross-process MCP server / Control Hub listeners on Windows
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, EmergencyStopEventName))
                    {
                        ev.Set();
                    }
                }
                catch { }

                try { NativeMethods.MessageBeep(0x00000010); } catch { }
            }

            // Immediately disable Full Auto in memory and on disk
            try
            {
                if (Settings.Current != null && Settings.Current.LocalAiDesktopControlFullAuto)
                {
                    Settings.Current.LocalAiDesktopControlFullAuto = false;
                    Settings.Save();
                }

                if (!string.IsNullOrWhiteSpace(baseDirectory))
                {
                    LocalAiConfig cfg = LocalAiManager.LoadConfig(baseDirectory);
                    if (cfg != null && cfg.DesktopControlFullAuto)
                    {
                        cfg.DesktopControlFullAuto = false;
                        LocalAiManager.SaveConfigObject(baseDirectory, cfg);
                    }
                    else if (Settings.Current != null)
                    {
                        LocalAiManager.SaveConfig(baseDirectory, Settings.Current);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Emergency Stop failed to persist Full Auto disable: {ex.Message}");
            }

            Logger.Warn("EMERGENCY STOP (Ctrl+Alt+Esc) triggered! Halted Desktop GUI automation and disabled Full Auto.");
        }

        public static void ResetEmergencyStop()
        {
            lock (EmergencyGate)
            {
                _emergencyStopActive = false;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, EmergencyStopEventName))
                    {
                        ev.Reset();
                    }
                }
                catch { }
            }
        }

        public static CancellationToken CreateActionToken(CancellationToken outer)
        {
            lock (EmergencyGate)
            {
                if (_emergencyStopActive)
                {
                    var cancelled = new CancellationTokenSource();
                    cancelled.Cancel();
                    return cancelled.Token;
                }
                return CancellationTokenSource.CreateLinkedTokenSource(outer, _activeRunCts.Token).Token;
            }
        }

        public static bool IsSensitiveTool(string toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return true;

            switch (toolName.Trim().ToLowerInvariant())
            {
                case "list_windows":
                case "get_ui_tree":
                case "screen_ocr":
                case "vision_inspect":
                case "read_file":
                case "list_directory":
                case "list_installed_apps":
                case "web_search":
                case "fetch_url":
                    return false;

                default:
                    return true;
            }
        }

        public static ActionConfirmationOutcome AuthorizeAction(
            string baseDirectory,
            string toolName,
            string summary,
            string details,
            bool fullAutoEnabled)
        {
            if (_emergencyStopActive)
                return ActionConfirmationOutcome.EmergencyStopped;

            if (!IsSensitiveTool(toolName))
                return ActionConfirmationOutcome.Allowed;

            if (fullAutoEnabled)
                return ActionConfirmationOutcome.Allowed;

            var prompt = new SensitiveActionPrompt
            {
                ToolName = toolName,
                Summary = summary ?? toolName,
                Details = details ?? string.Empty
            };

            ActionConfirmationOutcome outcome;
            if (ConfirmationHandlerOverride != null)
            {
                outcome = ConfirmationHandlerOverride(prompt);
            }
            else
            {
                outcome = ShowWindowsConfirmationDialog(prompt);
            }

            if (_emergencyStopActive)
                return ActionConfirmationOutcome.EmergencyStopped;

            if (outcome == ActionConfirmationOutcome.AllowedAndEnableFullAuto && !string.IsNullOrWhiteSpace(baseDirectory))
            {
                try
                {
                    if (Settings.Current != null)
                    {
                        Settings.Current.LocalAiDesktopControlFullAuto = true;
                        Settings.Save();
                    }
                    LocalAiConfig cfg = LocalAiManager.LoadConfig(baseDirectory) ?? new LocalAiConfig();
                    cfg.DesktopControlFullAuto = true;
                    LocalAiManager.SaveConfigObject(baseDirectory, cfg);
                }
                catch { }
            }

            return outcome;
        }

        private static ActionConfirmationOutcome ShowWindowsConfirmationDialog(SensitiveActionPrompt prompt)
        {
#if NETFRAMEWORK
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return ActionConfirmationOutcome.Denied;

            ActionConfirmationOutcome result = ActionConfirmationOutcome.Denied;
            using (var done = new ManualResetEventSlim(false))
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        Application.EnableVisualStyles();
                        using (var dlg = new Form
                        {
                            Text = "GFN Unchained — Confirm AI Desktop Action",
                            Size = new Size(490, 250),
                            StartPosition = FormStartPosition.CenterScreen,
                            TopMost = true,
                            BackColor = Color.FromArgb(13, 17, 23),
                            ForeColor = Color.WhiteSmoke,
                            FormBorderStyle = FormBorderStyle.FixedDialog,
                            MaximizeBox = false,
                            MinimizeBox = false
                        })
                        {
                            var lblTitle = new Label
                            {
                                Text = $"Allow Local AI action: {EscapeMnemonic(prompt.Summary)}",
                                Location = new System.Drawing.Point(16, 14),
                                Size = new Size(444, 24),
                                Font = new Font("Segoe UI", 9.6f, System.Drawing.FontStyle.Bold),
                                ForeColor = Color.FromArgb(16, 185, 129)
                            };

                            var txtDetails = new TextBox
                            {
                                Multiline = true,
                                ReadOnly = true,
                                ScrollBars = ScrollBars.Vertical,
                                Location = new System.Drawing.Point(16, 44),
                                Size = new Size(444, 100),
                                BackColor = Color.FromArgb(16, 22, 30),
                                ForeColor = Color.WhiteSmoke,
                                BorderStyle = BorderStyle.FixedSingle,
                                Font = new Font("Consolas", 8.6f),
                                Text = $"Tool: {prompt.ToolName}\r\n{prompt.Details}"
                            };

                            var lblHint = new Label
                            {
                                Text = "Press Ctrl+Alt+Esc anytime for Emergency Stop (halts automation && disables Full Auto).",
                                Location = new System.Drawing.Point(16, 150),
                                Size = new Size(444, 18),
                                Font = new Font("Segoe UI", 8.0f),
                                ForeColor = Color.FromArgb(251, 191, 36)
                            };

                            var btnAllow = new Button
                            {
                                Text = "Allow Once",
                                Location = new System.Drawing.Point(16, 174),
                                Size = new Size(120, 30),
                                FlatStyle = FlatStyle.Flat,
                                BackColor = Color.FromArgb(16, 185, 129),
                                ForeColor = Color.White,
                                Font = new Font("Segoe UI", 8.8f, System.Drawing.FontStyle.Bold)
                            };
                            btnAllow.FlatAppearance.BorderSize = 0;
                            btnAllow.Click += (s, e) => { result = ActionConfirmationOutcome.Allowed; dlg.Close(); };

                            var btnFullAuto = new Button
                            {
                                Text = "Allow && Full Auto",
                                Location = new System.Drawing.Point(144, 174),
                                Size = new Size(168, 30),
                                FlatStyle = FlatStyle.Flat,
                                BackColor = Color.FromArgb(30, 41, 59),
                                ForeColor = Color.WhiteSmoke,
                                Font = new Font("Segoe UI", 8.6f, System.Drawing.FontStyle.Bold)
                            };
                            btnFullAuto.FlatAppearance.BorderColor = Color.FromArgb(51, 65, 85);
                            btnFullAuto.Click += (s, e) => { result = ActionConfirmationOutcome.AllowedAndEnableFullAuto; dlg.Close(); };

                            var btnDeny = new Button
                            {
                                Text = "Deny",
                                Location = new System.Drawing.Point(320, 174),
                                Size = new Size(140, 30),
                                FlatStyle = FlatStyle.Flat,
                                BackColor = Color.FromArgb(127, 29, 29),
                                ForeColor = Color.White,
                                Font = new Font("Segoe UI", 8.8f, System.Drawing.FontStyle.Bold)
                            };
                            btnDeny.FlatAppearance.BorderSize = 0;
                            btnDeny.Click += (s, e) => { result = ActionConfirmationOutcome.Denied; dlg.Close(); };

                            int secondsLeft = 45;
                            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                            timer.Tick += (s, e) =>
                            {
                                if (_emergencyStopActive)
                                {
                                    result = ActionConfirmationOutcome.EmergencyStopped;
                                    timer.Stop();
                                    dlg.Close();
                                    return;
                                }
                                secondsLeft--;
                                btnDeny.Text = $"Deny ({secondsLeft}s)";
                                if (secondsLeft <= 0)
                                {
                                    result = ActionConfirmationOutcome.Denied;
                                    timer.Stop();
                                    dlg.Close();
                                }
                            };
                            dlg.Shown += (s, e) => timer.Start();
                            dlg.FormClosed += (s, e) => { timer.Stop(); timer.Dispose(); };
                            dlg.CancelButton = btnDeny;

                            dlg.Controls.AddRange(new Control[] { lblTitle, txtDetails, lblHint, btnAllow, btnFullAuto, btnDeny });
                            dlg.ShowDialog();
                        }
                    }
                    catch
                    {
                        result = ActionConfirmationOutcome.Denied;
                    }
                    finally
                    {
                        done.Set();
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                done.Wait(TimeSpan.FromSeconds(50));
            }

            return result;
#else
            return ActionConfirmationOutcome.Denied;
#endif
        }

        private static string EscapeMnemonic(string text) =>
            (text ?? string.Empty).Replace("&", "&&");

        /// <summary>
        /// Decides whether a UI Automation tree is sparse/empty/custom-rendered (e.g., Electron, DirectX,
        /// canvas, custom game launcher/installer) and should auto-trigger Tier 1 OCR + Tier 2 Vision fallback.
        /// </summary>
        public static bool ShouldTriggerVisualFallback(List<UiElementNode> elements)
        {
            if (elements == null || elements.Count == 0)
                return true;

            int meaningfulInteractive = 0;
            foreach (UiElementNode el in elements)
            {
                if (el == null)
                    continue;
                if (el.Depth == 0)
                    continue; // root window itself

                bool hasLabel = !string.IsNullOrWhiteSpace(el.Name) || !string.IsNullOrWhiteSpace(el.Value);
                string ct = (el.ControlType ?? string.Empty).ToLowerInvariant();
                bool isContainerOnly = ct == "window" || ct == "pane" || ct == "group" || ct == "titlebar" || ct == "scrollbar";
                if (hasLabel && !isContainerOnly)
                    meaningfulInteractive++;
            }

            return meaningfulInteractive <= 2;
        }

        public static List<DesktopWindowInfo> ListWindows()
        {
            var results = new List<DesktopWindowInfo>();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return results;

            IntPtr fg = NativeMethods.GetForegroundWindow();
            NativeMethods.EnumWindows((hwnd, lParam) =>
            {
                if (!NativeMethods.IsWindowVisible(hwnd))
                    return true;

                var titleSb = new StringBuilder(512);
                int len = NativeMethods.GetWindowText(hwnd, titleSb, titleSb.Capacity);
                if (len <= 0)
                    return true;

                string title = titleSb.ToString().Trim();
                if (string.IsNullOrEmpty(title))
                    return true;

                var clsSb = new StringBuilder(256);
                NativeMethods.GetClassName(hwnd, clsSb, clsSb.Capacity);
                string cls = clsSb.ToString();
                if (cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                    cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                string procName = string.Empty;
                try
                {
                    using (Process p = Process.GetProcessById((int)pid))
                    {
                        procName = p.ProcessName;
                    }
                }
                catch { }

                NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect);
                if (rect.Width <= 0 && rect.Height <= 0 && !NativeMethods.IsIconic(hwnd))
                    return true;

                results.Add(new DesktopWindowInfo
                {
                    Hwnd = hwnd.ToInt64(),
                    Title = title,
                    ProcessName = procName,
                    Pid = (int)pid,
                    ClassName = cls,
                    Bounds = new ScreenBounds
                    {
                        X = rect.Left,
                        Y = rect.Top,
                        Width = Math.Max(0, rect.Width),
                        Height = Math.Max(0, rect.Height)
                    },
                    IsMinimized = NativeMethods.IsIconic(hwnd),
                    IsForeground = hwnd == fg
                });
                return true;
            }, IntPtr.Zero);

            return results;
        }

        public static DesktopWindowInfo FindTargetWindow(string hwndHex, string titleQuery, string processQuery)
        {
            List<DesktopWindowInfo> windows = ListWindows();
            if (!string.IsNullOrWhiteSpace(hwndHex))
            {
                if (TryParseHwnd(hwndHex, out long targetHwnd))
                {
                    DesktopWindowInfo exact = windows.FirstOrDefault(w => w.Hwnd == targetHwnd);
                    if (exact != null)
                        return exact;
                }
            }

            if (!string.IsNullOrWhiteSpace(titleQuery))
            {
                string q = titleQuery.Trim();
                DesktopWindowInfo byTitle = windows.FirstOrDefault(w =>
                    w.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
                if (byTitle != null)
                    return byTitle;
            }

            if (!string.IsNullOrWhiteSpace(processQuery))
            {
                string p = processQuery.Trim();
                if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    p = p.Substring(0, p.Length - 4);
                DesktopWindowInfo byProc = windows.FirstOrDefault(w =>
                    string.Equals(w.ProcessName, p, StringComparison.OrdinalIgnoreCase) ||
                    w.ProcessName.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
                if (byProc != null)
                    return byProc;
            }

            return null;
        }

        public static bool TryParseHwnd(string raw, out long hwnd)
        {
            hwnd = 0;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.TryParse(trimmed.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hwnd);

            return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out hwnd);
        }

        public static DesktopWindowInfo FocusWindow(string hwndHex, string titleQuery, string processQuery)
        {
            DesktopWindowInfo target = FindTargetWindow(hwndHex, titleQuery, processQuery);
            if (target == null)
                throw new InvalidOperationException("Target window not found. Call list_windows first to inspect available windows.");

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return target;

            IntPtr hwnd = new IntPtr(target.Hwnd);
            if (NativeMethods.IsIconic(hwnd))
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            else
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);

            IntPtr fg = NativeMethods.GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
            uint curThread = NativeMethods.GetCurrentThreadId();

            bool attached = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
                    attached = NativeMethods.AttachThreadInput(curThread, fgThread, true);

                NativeMethods.BringWindowToTop(hwnd);
                NativeMethods.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    NativeMethods.AttachThreadInput(curThread, fgThread, false);
            }

            Thread.Sleep(120);
            NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect);
            target.Bounds = new ScreenBounds
            {
                X = rect.Left,
                Y = rect.Top,
                Width = Math.Max(0, rect.Width),
                Height = Math.Max(0, rect.Height)
            };
            target.IsMinimized = NativeMethods.IsIconic(hwnd);
            target.IsForeground = NativeMethods.GetForegroundWindow() == hwnd;
            return target;
        }

        public static async Task<Dictionary<string, object>> InspectUiTreeWithFallbackAsync(
            string baseDirectory,
            string hwndHex,
            string titleQuery,
            string processQuery,
            int maxDepth,
            int maxElements,
            bool enableAutoVisualFallback,
            bool forceVisionFallback,
            CancellationToken cancellationToken)
        {
            int safeDepth = Math.Max(1, Math.Min(10, maxDepth <= 0 ? 5 : maxDepth));
            int safeMax = Math.Max(10, Math.Min(500, maxElements <= 0 ? 200 : maxElements));

            DesktopWindowInfo target = FindTargetWindow(hwndHex, titleQuery, processQuery);
            List<UiElementNode> elements = ReadUiAutomationTree(target, safeDepth, safeMax, cancellationToken);

            var payload = new Dictionary<string, object>
            {
                ["window"] = target != null ? (object)target.ToDictionary() : null,
                ["elementCount"] = elements.Count,
                ["elements"] = elements.Select(e => (object)e.ToDictionary()).ToList()
            };

            bool sparseOrEmpty = ShouldTriggerVisualFallback(elements);
            payload["visualFallbackTriggered"] = false;

            if (enableAutoVisualFallback && (sparseOrEmpty || forceVisionFallback))
            {
                payload["visualFallbackTriggered"] = true;
                payload["visualFallbackReason"] = forceVisionFallback
                    ? "Explicitly requested."
                    : "UI Automation returned an empty or custom-rendered window tree.";

                ScreenBounds captureBounds = target != null && target.Bounds.Width > 0 && target.Bounds.Height > 0
                    ? target.Bounds
                    : GetVirtualScreenBounds();

                // Tier 1 (Instant, 0 VRAM): Screen OCR
                OcrCaptureResult ocr = await RunScreenOcrAsync(baseDirectory, captureBounds, cancellationToken).ConfigureAwait(false);
                payload["ocrFallback"] = ocr.ToDictionary();

                // Tier 2 (Icon/Graphics fallback): built-in multimodal Qwen3.5 Vision on the live llama-server (0 extra VRAM)
                bool needTier2 = forceVisionFallback || !ocr.Available || ocr.Blocks.Count <= 2;
                if (needTier2)
                {
                    if (VisionHandlerOverride != null || LocalAiManager.IsVisionProjectorPresent(baseDirectory))
                    {
                        VisionInspectResult vision = await RunVisionInspectAsync(
                            baseDirectory,
                            captureBounds,
                            "Identify all clickable UI controls, buttons, icons, tabs, and text fields with their (x, y) pixel centers.",
                            cancellationToken).ConfigureAwait(false);
                        payload["visionFallback"] = vision.ToDictionary();
                    }
                    else
                    {
                        payload["visionFallback"] = new Dictionary<string, object>
                        {
                            ["available"] = false,
                            ["message"] = "Vision projector (mmproj) is not installed yet. Click 'Install' in Control Hub -> Local AI to install Qwen3.5-35B-A3B + its paired mmproj."
                        };
                    }
                }
            }

            return payload;
        }

        private static List<UiElementNode> ReadUiAutomationTree(
            DesktopWindowInfo target,
            int maxDepth,
            int maxElements,
            CancellationToken cancellationToken)
        {
            var nodes = new List<UiElementNode>();
#if NETFRAMEWORK
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return nodes;

            try
            {
                AutomationElement root = target != null
                    ? AutomationElement.FromHandle(new IntPtr(target.Hwnd))
                    : AutomationElement.RootElement;
                if (root == null)
                    return nodes;

                TreeWalker walker = TreeWalker.ControlViewWalker;
                var stack = new Stack<(AutomationElement Element, int Depth)>();
                stack.Push((root, 0));

                while (stack.Count > 0 && nodes.Count < maxElements && !cancellationToken.IsCancellationRequested)
                {
                    var current = stack.Pop();
                    AutomationElement el = current.Element;
                    int depth = current.Depth;

                    try
                    {
                        string name = el.Current.Name ?? string.Empty;
                        string controlType = el.Current.ControlType?.ProgrammaticName ?? string.Empty;
                        if (controlType.StartsWith("ControlType.", StringComparison.OrdinalIgnoreCase))
                            controlType = controlType.Substring("ControlType.".Length);
                        string automationId = el.Current.AutomationId ?? string.Empty;
                        bool isEnabled = el.Current.IsEnabled;

                        System.Windows.Rect rect = el.Current.BoundingRectangle;
                        var bounds = new ScreenBounds();
                        if (!rect.IsEmpty && !double.IsInfinity(rect.X) && !double.IsNaN(rect.X))
                        {
                            bounds.X = (int)Math.Round(rect.X);
                            bounds.Y = (int)Math.Round(rect.Y);
                            bounds.Width = Math.Max(0, (int)Math.Round(rect.Width));
                            bounds.Height = Math.Max(0, (int)Math.Round(rect.Height));
                        }

                        string value = TryReadElementValue(el);

                        if (depth == 0 || !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(value) ||
                            !string.IsNullOrWhiteSpace(automationId) || (bounds.Width > 0 && bounds.Height > 0))
                        {
                            nodes.Add(new UiElementNode
                            {
                                Name = Truncate(name, 160),
                                ControlType = controlType,
                                AutomationId = Truncate(automationId, 80),
                                Value = Truncate(value, 160),
                                IsEnabled = isEnabled,
                                Depth = depth,
                                Bounds = bounds
                            });
                        }

                        if (depth < maxDepth && nodes.Count < maxElements)
                        {
                            var children = new List<AutomationElement>();
                            AutomationElement child = walker.GetFirstChild(el);
                            int siblingGuard = 0;
                            while (child != null && siblingGuard++ < 150)
                            {
                                children.Add(child);
                                child = walker.GetNextSibling(child);
                            }

                            for (int i = children.Count - 1; i >= 0; i--)
                                stack.Push((children[i], depth + 1));
                        }
                    }
                    catch
                    {
                        // Element disappeared mid-traversal; skip cleanly.
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"UI Automation traversal failed: {ex.Message}");
            }
#endif
            return nodes;
        }

#if NETFRAMEWORK
        private static string TryReadElementValue(AutomationElement el)
        {
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object valObj) && valObj is ValuePattern vp)
                    return vp.Current.Value ?? string.Empty;
            }
            catch { }

            try
            {
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object togObj) && togObj is TogglePattern tp)
                    return tp.Current.ToggleState.ToString();
            }
            catch { }

            return string.Empty;
        }
#endif

        public static void Click(int x, int y, string button = "left", int clicks = 1)
        {
            ThrowIfEmergencyStopped();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string btn = (button ?? "left").Trim().ToLowerInvariant();
            uint downFlag;
            uint upFlag;
            switch (btn)
            {
                case "right":
                    downFlag = NativeMethods.MOUSEEVENTF_RIGHTDOWN;
                    upFlag = NativeMethods.MOUSEEVENTF_RIGHTUP;
                    break;
                case "middle":
                    downFlag = NativeMethods.MOUSEEVENTF_MIDDLEDOWN;
                    upFlag = NativeMethods.MOUSEEVENTF_MIDDLEUP;
                    break;
                default:
                    downFlag = NativeMethods.MOUSEEVENTF_LEFTDOWN;
                    upFlag = NativeMethods.MOUSEEVENTF_LEFTUP;
                    break;
            }

            NativeMethods.SetCursorPos(x, y);
            Thread.Sleep(25);

            int repeat = Math.Max(1, Math.Min(3, clicks));
            int cbSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));

            for (int i = 0; i < repeat; i++)
            {
                ThrowIfEmergencyStopped();
                var inputs = new NativeMethods.INPUT[2];
                inputs[0].type = NativeMethods.INPUT_MOUSE;
                inputs[0].U.mi.dwFlags = downFlag;
                inputs[1].type = NativeMethods.INPUT_MOUSE;
                inputs[1].U.mi.dwFlags = upFlag;

                NativeMethods.SendInput((uint)inputs.Length, inputs, cbSize);
                if (i + 1 < repeat)
                    Thread.Sleep(55);
            }
        }

        public static void Scroll(int x, int y, int deltaNotches, bool horizontal = false)
        {
            ThrowIfEmergencyStopped();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            NativeMethods.SetCursorPos(x, y);
            Thread.Sleep(20);

            int wheelDelta = deltaNotches * 120;
            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_MOUSE;
            inputs[0].U.mi.dwFlags = horizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL;
            inputs[0].U.mi.mouseData = unchecked((uint)wheelDelta);

            NativeMethods.SendInput(1, inputs, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
        }

        public static void TypeText(string text, bool pressEnter = false)
        {
            ThrowIfEmergencyStopped();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string safe = text ?? string.Empty;
            int cbSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));

            foreach (char ch in safe)
            {
                ThrowIfEmergencyStopped();

                if (ch == '\r')
                    continue;
                if (ch == '\n')
                {
                    SendVirtualKeyTap(0x0D, extended: false);
                    continue;
                }

                var inputs = new NativeMethods.INPUT[2];
                inputs[0].type = NativeMethods.INPUT_KEYBOARD;
                inputs[0].U.ki.wVk = 0;
                inputs[0].U.ki.wScan = ch;
                inputs[0].U.ki.dwFlags = NativeMethods.KEYEVENTF_UNICODE;

                inputs[1].type = NativeMethods.INPUT_KEYBOARD;
                inputs[1].U.ki.wVk = 0;
                inputs[1].U.ki.wScan = ch;
                inputs[1].U.ki.dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP;

                NativeMethods.SendInput(2, inputs, cbSize);
            }

            if (pressEnter)
            {
                ThrowIfEmergencyStopped();
                SendVirtualKeyTap(0x0D, extended: false);
            }
        }

        public static List<ushort> ParseKeyCombo(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo))
                throw new ArgumentException("Key combination is required (e.g. 'Ctrl+L', 'Enter', 'Alt+F4').");

            string[] tokens = combo.Split(new[] { '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var keys = new List<ushort>();
            foreach (string raw in tokens)
            {
                if (!TryMapKeyNameToVk(raw.Trim(), out ushort vk))
                    throw new ArgumentException($"Unsupported key name: '{raw}'.");
                keys.Add(vk);
            }

            if (keys.Count == 0)
                throw new ArgumentException("No valid keys parsed.");

            return keys;
        }

        public static void PressKeys(string combo)
        {
            ThrowIfEmergencyStopped();
            List<ushort> vks = ParseKeyCombo(combo);
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            int cbSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));
            var inputs = new List<NativeMethods.INPUT>(vks.Count * 2);

            foreach (ushort vk in vks)
            {
                var down = new NativeMethods.INPUT { type = NativeMethods.INPUT_KEYBOARD };
                down.U.ki.wVk = vk;
                down.U.ki.dwFlags = IsExtendedVirtualKey(vk) ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0;
                inputs.Add(down);
            }

            for (int i = vks.Count - 1; i >= 0; i--)
            {
                ushort vk = vks[i];
                var up = new NativeMethods.INPUT { type = NativeMethods.INPUT_KEYBOARD };
                up.U.ki.wVk = vk;
                up.U.ki.dwFlags = NativeMethods.KEYEVENTF_KEYUP | (IsExtendedVirtualKey(vk) ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0);
                inputs.Add(up);
            }

            NativeMethods.SendInput((uint)inputs.Count, inputs.ToArray(), cbSize);
        }

        private static void SendVirtualKeyTap(ushort vk, bool extended)
        {
            int cbSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));
            uint ext = extended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0;
            var inputs = new NativeMethods.INPUT[2];
            inputs[0].type = NativeMethods.INPUT_KEYBOARD;
            inputs[0].U.ki.wVk = vk;
            inputs[0].U.ki.dwFlags = ext;
            inputs[1].type = NativeMethods.INPUT_KEYBOARD;
            inputs[1].U.ki.wVk = vk;
            inputs[1].U.ki.dwFlags = ext | NativeMethods.KEYEVENTF_KEYUP;
            NativeMethods.SendInput(2, inputs, cbSize);
        }

        private static bool IsExtendedVirtualKey(ushort vk) =>
            vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 ||
            vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 ||
            vk == 0x2D || vk == 0x2E || vk == 0x5B || vk == 0x5C;

        public static bool TryMapKeyNameToVk(string name, out ushort vk)
        {
            vk = 0;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string key = name.Trim().ToLowerInvariant();
            switch (key)
            {
                case "ctrl":
                case "control":
                case "lctrl": vk = 0x11; return true;
                case "alt":
                case "menu": vk = 0x12; return true;
                case "shift": vk = 0x10; return true;
                case "win":
                case "lwin":
                case "super":
                case "meta": vk = 0x5B; return true;
                case "enter":
                case "return": vk = 0x0D; return true;
                case "esc":
                case "escape": vk = 0x1B; return true;
                case "tab": vk = 0x09; return true;
                case "space": vk = 0x20; return true;
                case "backspace":
                case "back": vk = 0x08; return true;
                case "del":
                case "delete": vk = 0x2E; return true;
                case "ins":
                case "insert": vk = 0x2D; return true;
                case "home": vk = 0x24; return true;
                case "end": vk = 0x23; return true;
                case "pgup":
                case "pageup": vk = 0x21; return true;
                case "pgdn":
                case "pagedown": vk = 0x22; return true;
                case "left": vk = 0x25; return true;
                case "up": vk = 0x26; return true;
                case "right": vk = 0x27; return true;
                case "down": vk = 0x28; return true;
            }

            if (key.Length == 1)
            {
                char c = char.ToUpperInvariant(key[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                {
                    vk = (ushort)c;
                    return true;
                }
            }

            if (key.StartsWith("f", StringComparison.Ordinal) &&
                int.TryParse(key.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fNum) &&
                fNum >= 1 && fNum <= 24)
            {
                vk = (ushort)(0x6F + fNum);
                return true;
            }

            return false;
        }

        public static ScreenBounds GetVirtualScreenBounds()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                int x = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
                int y = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
                int w = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
                int h = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
                if (w > 0 && h > 0)
                    return new ScreenBounds { X = x, Y = y, Width = w, Height = h };
            }

            return new ScreenBounds { X = 0, Y = 0, Width = 1920, Height = 1080 };
        }

        public static byte[] CaptureRegionPng(ScreenBounds region, out ScreenBounds actualBounds)
        {
            ScreenBounds virtualScreen = GetVirtualScreenBounds();
            ScreenBounds req = region != null && region.Width > 0 && region.Height > 0 ? region : virtualScreen;

            int left = Math.Max(virtualScreen.X, req.X);
            int top = Math.Max(virtualScreen.Y, req.Y);
            int right = Math.Min(virtualScreen.X + virtualScreen.Width, req.X + req.Width);
            int bottom = Math.Min(virtualScreen.Y + virtualScreen.Height, req.Y + req.Height);

            int width = Math.Max(1, right - left);
            int height = Math.Max(1, bottom - top);
            actualBounds = new ScreenBounds { X = left, Y = top, Width = width, Height = height };

#if NETFRAMEWORK
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Array.Empty<byte>();

            using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            using (Graphics g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.CopyFromScreen(left, top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
#else
            return Array.Empty<byte>();
#endif
        }

        /// <summary>
        /// Tier 1 Visual Fallback (Instant, 0 VRAM): runs Windows built-in WinRT Windows.Media.Ocr.OcrEngine
        /// over a captured region screenshot and returns detected text lines with clickable screen-space (x, y) boxes.
        /// </summary>
        public static async Task<OcrCaptureResult> RunScreenOcrAsync(
            string baseDirectory,
            ScreenBounds region,
            CancellationToken cancellationToken)
        {
            ThrowIfEmergencyStopped();
            ScreenBounds targetRegion = region ?? GetVirtualScreenBounds();

            if (OcrHandlerOverride != null)
                return await OcrHandlerOverride(baseDirectory, targetRegion, cancellationToken).ConfigureAwait(false);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return new OcrCaptureResult
                {
                    Available = false,
                    CaptureBounds = targetRegion,
                    Error = "Windows.Media.Ocr is only available on Windows."
                };
            }

            return await Task.Run(() => RunWindowsMediaOcr(targetRegion, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        private static OcrCaptureResult RunWindowsMediaOcr(ScreenBounds region, CancellationToken cancellationToken)
        {
            var result = new OcrCaptureResult { CaptureBounds = region };
            try
            {
                byte[] pngBytes = CaptureRegionPng(region, out ScreenBounds actual);
                result.CaptureBounds = actual;
                if (pngBytes == null || pngBytes.Length == 0)
                {
                    result.Available = false;
                    result.Error = "Screenshot capture returned empty bytes.";
                    return result;
                }

                // Resolve Windows 10/11 built-in WinRT OCR types without compile-time .winmd or NuGet packages.
                Type ocrEngineType = ResolveWinRtType("Windows.Media.Ocr.OcrEngine", "Windows.Media");
                Type bitmapDecoderType = ResolveWinRtType("Windows.Graphics.Imaging.BitmapDecoder", "Windows.Graphics");
                Type memStreamType = ResolveWinRtType("Windows.Storage.Streams.InMemoryRandomAccessStream", "Windows.Storage");
                Type dataWriterType = ResolveWinRtType("Windows.Storage.Streams.DataWriter", "Windows.Storage");
                Type langType = ResolveWinRtType("Windows.Globalization.Language", "Windows.Globalization");

                if (ocrEngineType == null || bitmapDecoderType == null || memStreamType == null || dataWriterType == null)
                {
                    result.Available = false;
                    result.Error = "Windows.Media.Ocr WinRT runtime is not available on this Windows image.";
                    return result;
                }

                MethodInfo tryCreateUserLangs = ocrEngineType.GetMethod("TryCreateFromUserProfileLanguages", BindingFlags.Public | BindingFlags.Static);
                object engine = tryCreateUserLangs?.Invoke(null, null);
                if (engine == null && langType != null)
                {
                    object enLang = Activator.CreateInstance(langType, new object[] { "en-US" });
                    MethodInfo tryCreateLang = ocrEngineType.GetMethod("TryCreateFromLanguage", BindingFlags.Public | BindingFlags.Static);
                    engine = tryCreateLang?.Invoke(null, new[] { enLang });
                }

                if (engine == null)
                {
                    result.Available = false;
                    result.Error = "Windows OCR language pack is not installed on this VM.";
                    return result;
                }

                object ras = Activator.CreateInstance(memStreamType);
                try
                {
                    object writer = Activator.CreateInstance(dataWriterType, new[] { ras });
                    dataWriterType.GetMethod("WriteBytes", new[] { typeof(byte[]) })?.Invoke(writer, new object[] { pngBytes });
                    object storeOp = dataWriterType.GetMethod("StoreAsync")?.Invoke(writer, null);
                    WaitWinRtAsyncOp(storeOp, cancellationToken);
                    object flushOp = dataWriterType.GetMethod("FlushAsync")?.Invoke(writer, null);
                    WaitWinRtAsyncOp(flushOp, cancellationToken);
                    dataWriterType.GetMethod("DetachStream")?.Invoke(writer, null);
                    if (writer is IDisposable dispWriter)
                        dispWriter.Dispose();

                    memStreamType.GetMethod("Seek")?.Invoke(ras, new object[] { (ulong)0 });

                    MethodInfo createDecoder = bitmapDecoderType.GetMethod("CreateAsync", BindingFlags.Public | BindingFlags.Static);
                    object decoder = WaitWinRtAsyncOp(createDecoder?.Invoke(null, new[] { ras }), cancellationToken);
                    if (decoder == null)
                    {
                        result.Available = false;
                        result.Error = "BitmapDecoder.CreateAsync returned null.";
                        return result;
                    }

                    MethodInfo getSoftBmp = decoder.GetType().GetMethod("GetSoftwareBitmapAsync", Type.EmptyTypes);
                    object softwareBitmap = WaitWinRtAsyncOp(getSoftBmp?.Invoke(decoder, null), cancellationToken);
                    if (softwareBitmap == null)
                    {
                        result.Available = false;
                        result.Error = "BitmapDecoder.GetSoftwareBitmapAsync returned null.";
                        return result;
                    }

                    try
                    {
                        MethodInfo recognize = ocrEngineType.GetMethod("RecognizeAsync");
                        object ocrRes = WaitWinRtAsyncOp(recognize?.Invoke(engine, new[] { softwareBitmap }), cancellationToken);
                        if (ocrRes != null)
                        {
                            result.Available = true;
                            var linesObj = ocrRes.GetType().GetProperty("Lines")?.GetValue(ocrRes) as System.Collections.IEnumerable;
                            if (linesObj != null)
                            {
                                foreach (object line in linesObj)
                                {
                                    string lineText = line.GetType().GetProperty("Text")?.GetValue(line)?.ToString() ?? string.Empty;
                                    var wordsObj = line.GetType().GetProperty("Words")?.GetValue(line) as System.Collections.IEnumerable;
                                    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                                    bool anyWord = false;

                                    if (wordsObj != null)
                                    {
                                        foreach (object word in wordsObj)
                                        {
                                            object rectObj = word.GetType().GetProperty("BoundingRect")?.GetValue(word);
                                            if (rectObj == null)
                                                continue;
                                            double wx = Convert.ToDouble(rectObj.GetType().GetProperty("X")?.GetValue(rectObj) ?? 0.0, CultureInfo.InvariantCulture);
                                            double wy = Convert.ToDouble(rectObj.GetType().GetProperty("Y")?.GetValue(rectObj) ?? 0.0, CultureInfo.InvariantCulture);
                                            double ww = Convert.ToDouble(rectObj.GetType().GetProperty("Width")?.GetValue(rectObj) ?? 0.0, CultureInfo.InvariantCulture);
                                            double wh = Convert.ToDouble(rectObj.GetType().GetProperty("Height")?.GetValue(rectObj) ?? 0.0, CultureInfo.InvariantCulture);
                                            minX = Math.Min(minX, wx);
                                            minY = Math.Min(minY, wy);
                                            maxX = Math.Max(maxX, wx + ww);
                                            maxY = Math.Max(maxY, wy + wh);
                                            anyWord = true;
                                        }
                                    }

                                    if (anyWord && !string.IsNullOrWhiteSpace(lineText))
                                    {
                                        result.Blocks.Add(new OcrTextBlock
                                        {
                                            Text = lineText.Trim(),
                                            Bounds = new ScreenBounds
                                            {
                                                X = actual.X + (int)Math.Round(minX),
                                                Y = actual.Y + (int)Math.Round(minY),
                                                Width = Math.Max(1, (int)Math.Round(maxX - minX)),
                                                Height = Math.Max(1, (int)Math.Round(maxY - minY))
                                            }
                                        });
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (softwareBitmap is IDisposable dispBmp)
                            dispBmp.Dispose();
                    }
                }
                finally
                {
                    if (ras is IDisposable dispRas)
                        dispRas.Dispose();
                }
            }
            catch (Exception ex)
            {
                result.Available = false;
                result.Error = $"Screen OCR error: {ex.Message}";
            }

            return result;
        }

        private static Type ResolveWinRtType(string fullTypeName, string winRtAssemblyHint)
        {
            Type t = Type.GetType($"{fullTypeName}, {winRtAssemblyHint}, ContentType=WindowsRuntime", throwOnError: false);
            if (t != null)
                return t;
            return Type.GetType($"{fullTypeName}, Windows, ContentType=WindowsRuntime", throwOnError: false);
        }

        private static object WaitWinRtAsyncOp(object asyncOp, CancellationToken cancellationToken)
        {
            if (asyncOp == null)
                return null;

            Type t = asyncOp.GetType();
            PropertyInfo statusProp = t.GetProperty("Status");
            MethodInfo getResults = t.GetMethod("GetResults");
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);

            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfEmergencyStopped();

                object statusVal = statusProp?.GetValue(asyncOp);
                int statusInt = statusVal != null ? Convert.ToInt32(statusVal, CultureInfo.InvariantCulture) : 1;
                if (statusInt == 1) // AsyncStatus.Completed
                    return getResults?.Invoke(asyncOp, null);
                if (statusInt == 2) // Canceled
                    throw new OperationCanceledException("WinRT OCR operation canceled.");
                if (statusInt == 3) // Error
                {
                    object err = t.GetProperty("ErrorCode")?.GetValue(asyncOp);
                    throw new InvalidOperationException($"WinRT async operation failed: {err}");
                }
                Thread.Sleep(15);
            }

            throw new TimeoutException("WinRT OCR operation timed out.");
        }

        private static readonly HttpClient VisionHttp = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };

        /// <summary>
        /// Builds the OpenAI multimodal chat/completions JSON request sent to the already-running
        /// llama-server.exe (loaded with Qwen3.5-35B-A3B + mmproj-Q8_0) for fast Tier 2 icon/graphics inspection.
        /// Disables thinking for this utility call so coordinates return quickly without wasting tokens.
        /// </summary>
        public static string BuildVisionChatRequestJson(string modelAlias, string base64Png, string structuredPrompt)
        {
            string model = string.IsNullOrWhiteSpace(modelAlias) ? LocalAiManager.DefaultModelAlias : modelAlias.Trim();
            var payload = new Dictionary<string, object>
            {
                ["model"] = model,
                ["temperature"] = 0.1,
                ["max_tokens"] = 1024,
                ["reasoning_effort"] = "none",
                ["chat_template_kwargs"] = new Dictionary<string, object>
                {
                    ["enable_thinking"] = false
                },
                ["messages"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["role"] = "user",
                        ["content"] = new List<object>
                        {
                            new Dictionary<string, object>
                            {
                                ["type"] = "text",
                                ["text"] = structuredPrompt ?? string.Empty
                            },
                            new Dictionary<string, object>
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new Dictionary<string, object>
                                {
                                    ["url"] = "data:image/png;base64," + (base64Png ?? string.Empty)
                                }
                            }
                        }
                    }
                }
            };
            return MiniJson.Serialize(payload);
        }

        /// <summary>
        /// Tier 2 Visual Fallback (Icon/Graphics): captures screenshot and sends it directly to the
        /// already-running multimodal llama-server.exe (Huihui-Qwen3.5-35B-A3B-abliterated + mmproj-Q8_0).
        /// Uses zero extra VRAM and requires no separate Vision model download.
        /// </summary>
        public static async Task<VisionInspectResult> RunVisionInspectAsync(
            string baseDirectory,
            ScreenBounds region,
            string prompt,
            CancellationToken cancellationToken,
            HttpClient httpClientOverride = null,
            byte[] pngBytesOverride = null)
        {
            ThrowIfEmergencyStopped();
            ScreenBounds targetRegion = region ?? GetVirtualScreenBounds();
            string effectivePrompt = string.IsNullOrWhiteSpace(prompt)
                ? "List all clickable UI elements, icons, buttons, and inputs visible in this screenshot."
                : prompt.Trim();

            if (VisionHandlerOverride != null)
                return await VisionHandlerOverride(baseDirectory, targetRegion, effectivePrompt, cancellationToken).ConfigureAwait(false);

            LocalAiConfig cfg = LocalAiManager.LoadConfig(baseDirectory);
            int port = cfg != null ? LocalAiManager.ClampPort(cfg.Port) : LocalAiManager.ClampPort(Settings.Current?.LocalAiPort ?? LocalAiManager.DefaultPort);
            string modelPath = LocalAiManager.ResolveModelPath(baseDirectory, cfg?.ModelPath ?? Settings.Current?.LocalAiModelPath, cfg?.ModelUrl ?? Settings.Current?.LocalAiModelUrl);
            string modelAlias = LocalAiManager.DeriveModelAlias(modelPath);

            if (pngBytesOverride == null && !LocalAiManager.IsVisionProjectorPresent(baseDirectory))
            {
                return new VisionInspectResult
                {
                    Available = false,
                    Model = modelAlias,
                    CaptureBounds = targetRegion,
                    Error = "Vision projector (mmproj) is not installed yet. Click Install in Control Hub -> Local AI."
                };
            }

            ScreenBounds actual;
            byte[] pngBytes;
            if (pngBytesOverride != null)
            {
                pngBytes = pngBytesOverride;
                actual = targetRegion;
            }
            else
            {
                pngBytes = CaptureRegionPng(targetRegion, out actual);
            }

            if (pngBytes == null || pngBytes.Length == 0)
            {
                return new VisionInspectResult
                {
                    Available = false,
                    Model = modelAlias,
                    CaptureBounds = actual,
                    Error = "Failed to capture screenshot."
                };
            }

            string structuredPrompt =
                $"Image dimensions are {actual.Width}x{actual.Height} pixels. {effectivePrompt} " +
                "Return ONLY valid JSON: {\"summary\":\"short description\",\"elements\":[{\"label\":\"name\",\"type\":\"button|icon|input|link|menu\",\"x\":123,\"y\":456}]} " +
                "where (x, y) are pixel coordinates inside this image.";

            string requestJson = BuildVisionChatRequestJson(modelAlias, Convert.ToBase64String(pngBytes), structuredPrompt);
            string endpoint = LocalAiManager.BuildApiBaseUrl(port) + "/chat/completions";
            HttpClient client = httpClientOverride ?? VisionHttp;
            CancellationToken actionToken = CreateActionToken(cancellationToken);

            try
            {
                using (var content = new StringContent(requestJson, Encoding.UTF8, "application/json"))
                using (HttpResponseMessage resp = await client.PostAsync(endpoint, content, actionToken).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new VisionInspectResult
                        {
                            Available = false,
                            Model = modelAlias,
                            CaptureBounds = actual,
                            Error = $"llama-server multimodal endpoint returned HTTP {(int)resp.StatusCode}: {Truncate(body, 280)}"
                        };
                    }

                    ThrowIfEmergencyStopped();

                    string assistantContent = ExtractChatCompletionContent(body);
                    return ParseVisionOutput(assistantContent, actual, modelAlias);
                }
            }
            catch (Exception ex)
            {
                return new VisionInspectResult
                {
                    Available = false,
                    Model = modelAlias,
                    CaptureBounds = actual,
                    Error = ex.Message
                };
            }
        }

        private static string ExtractChatCompletionContent(string responseJson)
        {
            Dictionary<string, object> root = MiniJson.ParseObject(responseJson);
            if (root != null &&
                root.TryGetValue("choices", out object choicesObj) &&
                choicesObj is List<object> choices &&
                choices.Count > 0 &&
                choices[0] is Dictionary<string, object> firstChoice &&
                firstChoice.TryGetValue("message", out object msgObj) &&
                msgObj is Dictionary<string, object> msg)
            {
                return MiniJson.GetString(msg, "content");
            }
            return responseJson ?? string.Empty;
        }

        /// <summary>
        /// Parses multimodal vision output (JSON or fallback text with (x, y) pairs) and maps
        /// image-relative coordinates into absolute screen coordinates using captureBounds.
        /// </summary>
        public static VisionInspectResult ParseVisionOutput(string rawOutput, ScreenBounds captureBounds, string modelName)
        {
            ScreenBounds bounds = captureBounds ?? new ScreenBounds { X = 0, Y = 0, Width = 1920, Height = 1080 };
            var res = new VisionInspectResult
            {
                Available = true,
                Model = modelName ?? LocalAiManager.DefaultModelAlias,
                CaptureBounds = bounds
            };

            string text = (rawOutput ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                return res;

            // Extract embedded JSON object if surrounded by markdown fences or llama CLI logs
            int firstBrace = text.IndexOf('{');
            int lastBrace = text.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                string jsonSlice = text.Substring(firstBrace, lastBrace - firstBrace + 1);
                try
                {
                    Dictionary<string, object> obj = MiniJson.ParseObject(jsonSlice);
                    if (obj != null)
                    {
                        res.Summary = MiniJson.GetString(obj, "summary");
                        if (obj.TryGetValue("elements", out object elObj) && elObj is List<object> elList)
                        {
                            foreach (object item in elList)
                            {
                                if (!(item is Dictionary<string, object> d))
                                    continue;
                                string label = MiniJson.GetString(d, "label");
                                string type = MiniJson.GetString(d, "type", "element");
                                int rx = MiniJson.GetInt(d, "x", -1);
                                int ry = MiniJson.GetInt(d, "y", -1);
                                if (rx >= 0 && ry >= 0)
                                {
                                    res.Elements.Add(new VisionElement
                                    {
                                        Label = label,
                                        Type = type,
                                        X = bounds.X + Math.Min(bounds.Width, rx),
                                        Y = bounds.Y + Math.Min(bounds.Height, ry)
                                    });
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(res.Summary) || res.Elements.Count > 0)
                            return res;
                    }
                }
                catch
                {
                    // Fall through to plain text + regex coordinate extraction
                }
            }

            res.Summary = Truncate(text, 1200);
            foreach (Match m in Regex.Matches(text, @"([^\r\n:()]{2,60})\s*[:\-]?\s*\(\s*(\d{1,5})\s*,\s*(\d{1,5})\s*\)"))
            {
                if (int.TryParse(m.Groups[2].Value, out int rx) && int.TryParse(m.Groups[3].Value, out int ry))
                {
                    res.Elements.Add(new VisionElement
                    {
                        Label = m.Groups[1].Value.Trim(' ', '-', '*', '"', '\''),
                        Type = "element",
                        X = bounds.X + Math.Min(bounds.Width, rx),
                        Y = bounds.Y + Math.Min(bounds.Height, ry)
                    });
                }
            }

            return res;
        }

        private static void ThrowIfEmergencyStopped()
        {
            if (_emergencyStopActive)
                throw new OperationCanceledException("Emergency Stop active (Ctrl+Alt+Esc). GUI automation halted and Full Auto disabled.");
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen)
                return s ?? string.Empty;
            return s.Substring(0, maxLen) + "...";
        }
    }
}
