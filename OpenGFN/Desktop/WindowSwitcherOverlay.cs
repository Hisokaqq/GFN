#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using OpenGFN.Core;

namespace OpenGFN.Desktop
{
    internal sealed class SwitcherWindowItem : IDisposable
    {
        public IntPtr Hwnd { get; set; }
        public string Title { get; set; }
        public string ProcessName { get; set; }
        public bool IsMinimized { get; set; }
        public Bitmap IconBitmap { get; set; }

        public void Dispose()
        {
            if (IconBitmap != null)
            {
                IconBitmap.Dispose();
                IconBitmap = null;
            }
        }
    }

    /// <summary>
    /// Dedicated STA UI host for the Alt+Tab window-switcher overlay.
    /// Runs on its own STA thread separate from the WH_KEYBOARD_LL hook thread so
    /// window enumeration, icon extraction, and GDI+ painting can never block the
    /// low-level keyboard hook or trigger Windows' LowLevelHooksTimeout.
    /// </summary>
    internal sealed class WindowSwitcherController : IDisposable
    {
        private readonly Action _onSessionClosed;
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private Thread _uiThread;
        private ApplicationContext _uiContext;
        private WindowSwitcherForm _form;
        private volatile bool _disposed;

        public WindowSwitcherController(Action onSessionClosed)
        {
            _onSessionClosed = onSessionClosed;
        }

        public IntPtr OverlayHandle => _form != null && !_form.IsDisposed ? _form.Handle : IntPtr.Zero;

        public void Start()
        {
            if (_disposed || _uiThread != null || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            _uiThread = new Thread(RunUiLoop)
            {
                IsBackground = true,
                Name = "GFN Unchained Alt-Tab UI"
            };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
            _ready.Wait(3000);
        }

        private void RunUiLoop()
        {
            try
            {
                Application.EnableVisualStyles();
                _form = new WindowSwitcherForm(HandleUserSessionClosed);
                // Force handle creation so BeginInvoke works immediately from the hook thread.
                IntPtr _ = _form.Handle;
                _uiContext = new ApplicationContext();
                _ready.Set();
                Application.Run(_uiContext);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Alt-Tab switcher UI thread failed: {ex.Message}");
                _ready.Set();
            }
            finally
            {
                if (_form != null && !_form.IsDisposed)
                {
                    try { _form.Dispose(); } catch { }
                }
            }
        }

        private void HandleUserSessionClosed()
        {
            _onSessionClosed?.Invoke();
        }

        public void PostStep(bool reverse)
        {
            PostToUi(() => _form.Step(reverse));
        }

        public void PostCommit()
        {
            PostToUi(() => _form.CommitSelection());
        }

        public void PostCancel()
        {
            PostToUi(() => _form.CancelSelection());
        }

        private void PostToUi(Action action)
        {
            if (_disposed)
                return;

            WindowSwitcherForm form = _form;
            if (form == null || form.IsDisposed || !form.IsHandleCreated)
                return;

            try
            {
                form.BeginInvoke(action);
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                _uiContext?.ExitThread();
            }
            catch
            {
            }
            _ready.Dispose();
        }
    }

    /// <summary>
    /// Borderless, dark obsidian/emerald WinForms Alt+Tab window-switcher overlay.
    /// Styled to match GFN Unchained Control Hub and designed for non-admin GFN VMs.
    /// </summary>
    internal sealed class WindowSwitcherForm : Form
    {
        private const int VK_MENU = 0x12;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;

        private const int MaxColumns = 6;
        private const int MaxVisibleRows = 3;
        private const int TileWidth = 152;
        private const int TileHeight = 112;
        private const int TileGap = 12;
        private const int OuterPadding = 20;
        private const int HeaderHeight = 36;
        private const int FooterHeight = 36;
        private const int IconSize = 40;

        private static readonly Color BgDark = Color.FromArgb(13, 17, 23);
        private static readonly Color BorderColor = Color.FromArgb(48, 62, 82);
        private static readonly Color CardBg = Color.FromArgb(24, 32, 44);
        private static readonly Color CardHoverBg = Color.FromArgb(30, 41, 56);
        private static readonly Color CardSelectedBg = Color.FromArgb(18, 48, 42);
        private static readonly Color Emerald = Color.FromArgb(16, 185, 129);
        private static readonly Color EmeraldSoft = Color.FromArgb(52, 211, 153);
        private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
        private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

        private readonly Action _onSessionClosed;
        private readonly System.Windows.Forms.Timer _altWatchdog;
        private readonly List<SwitcherWindowItem> _items = new List<SwitcherWindowItem>();
        private readonly List<Rectangle> _tileRects = new List<Rectangle>();
        private readonly List<int> _tileItemIndices = new List<int>();

        private int _selectedIndex = -1;
        private int _hoverIndex = -1;
        private bool _sessionOpen;

        public WindowSwitcherForm(Action onSessionClosed)
        {
            _onSessionClosed = onSessionClosed;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = BgDark;
            Opacity = 0.96;
            Size = new Size(400, 220);

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);

            _altWatchdog = new System.Windows.Forms.Timer { Interval = 100 };
            _altWatchdog.Tick += OnAltWatchdogTick;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW |
                              NativeMethods.WS_EX_TOPMOST |
                              NativeMethods.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void Step(bool reverse)
        {
            if (!_sessionOpen)
            {
                BeginSession(reverse);
                return;
            }

            if (_items.Count == 0)
            {
                CloseOverlay(activateSelected: false);
                return;
            }

            _selectedIndex = HotkeyService.ComputeNextSwitcherIndex(_selectedIndex, _items.Count, reverse);
            UpdateLayoutAndRepaint();
        }

        public void CommitSelection()
        {
            if (!_sessionOpen)
                return;

            CloseOverlay(activateSelected: true);
        }

        public void CancelSelection()
        {
            if (!_sessionOpen)
                return;

            CloseOverlay(activateSelected: false);
        }

        private void BeginSession(bool reverse)
        {
            ClearItems();

            IntPtr fg = NativeMethods.GetForegroundWindow();
            List<HotkeyService.SwitchableWindowInfo> rawWindows = HotkeyService.EnumSwitchableWindows(Handle);
            if (rawWindows.Count == 0)
            {
                _onSessionClosed?.Invoke();
                return;
            }

            foreach (HotkeyService.SwitchableWindowInfo win in rawWindows)
            {
                _items.Add(new SwitcherWindowItem
                {
                    Hwnd = win.Hwnd,
                    Title = win.Title,
                    ProcessName = GetProcessDisplayName(win.Hwnd),
                    IsMinimized = win.IsMinimized,
                    IconBitmap = TryExtractWindowIconBitmap(win.Hwnd)
                });
            }

            var hwnds = new List<IntPtr>(_items.Count);
            for (int i = 0; i < _items.Count; i++)
                hwnds.Add(_items[i].Hwnd);

            int fgIndex = FindForegroundIndex(hwnds, fg);
            _selectedIndex = HotkeyService.ComputeInitialSwitcherIndex(_items.Count, fgIndex, reverse);
            _hoverIndex = -1;
            _sessionOpen = true;

            UpdateLayoutAndShow();
            _altWatchdog.Start();
        }

        private static int FindForegroundIndex(List<IntPtr> hwnds, IntPtr fg)
        {
            if (fg == IntPtr.Zero)
                return -1;

            int idx = hwnds.IndexOf(fg);
            if (idx >= 0)
                return idx;

            IntPtr rootOwner = NativeMethods.GetAncestor(fg, NativeMethods.GA_ROOTOWNER);
            if (rootOwner != IntPtr.Zero && rootOwner != fg)
            {
                idx = hwnds.IndexOf(rootOwner);
                if (idx >= 0)
                    return idx;
            }

            IntPtr owner = NativeMethods.GetWindow(fg, NativeMethods.GW_OWNER);
            if (owner != IntPtr.Zero && owner != fg)
            {
                idx = hwnds.IndexOf(owner);
                if (idx >= 0)
                    return idx;
            }

            return -1;
        }

        private void CloseOverlay(bool activateSelected)
        {
            _altWatchdog.Stop();

            IntPtr target = IntPtr.Zero;
            if (activateSelected && _selectedIndex >= 0 && _selectedIndex < _items.Count)
                target = _items[_selectedIndex].Hwnd;

            _sessionOpen = false;
            _selectedIndex = -1;
            _hoverIndex = -1;

            if (Visible)
                Hide();

            ClearItems();
            _onSessionClosed?.Invoke();

            if (target != IntPtr.Zero)
            {
                HotkeyService.ActivateWindow(target);
            }
        }

        private void OnAltWatchdogTick(object sender, EventArgs e)
        {
            if (!_sessionOpen)
            {
                _altWatchdog.Stop();
                return;
            }

            if (!Settings.Current.SessionHotkeysEnabled)
            {
                CloseOverlay(activateSelected: false);
                return;
            }

            bool altDown = (NativeMethods.GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ||
                           (NativeMethods.GetAsyncKeyState(VK_LMENU) & 0x8000) != 0 ||
                           (NativeMethods.GetAsyncKeyState(VK_RMENU) & 0x8000) != 0;
            if (!altDown)
            {
                CloseOverlay(activateSelected: true);
            }
        }

        private void UpdateLayoutAndShow()
        {
            ComputeGeometry(out Size desiredSize);
            Rectangle workArea = Screen.FromPoint(Cursor.Position).WorkingArea;

            int x = workArea.Left + Math.Max(0, (workArea.Width - desiredSize.Width) / 2);
            int y = workArea.Top + Math.Max(0, (workArea.Height - desiredSize.Height) / 2);

            Bounds = new Rectangle(x, y, desiredSize.Width, desiredSize.Height);
            if (!Visible)
                Show();

            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_TOPMOST,
                x,
                y,
                desiredSize.Width,
                desiredSize.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

            Invalidate();
        }

        private void UpdateLayoutAndRepaint()
        {
            ComputeGeometry(out _);
            Invalidate();
        }

        private void ComputeGeometry(out Size formSize)
        {
            _tileRects.Clear();
            _tileItemIndices.Clear();

            int total = _items.Count;
            int maxVisible = MaxColumns * MaxVisibleRows;
            int visibleCount = Math.Min(total, maxVisible);

            int startIdx = 0;
            if (total > maxVisible && _selectedIndex >= 0)
            {
                int selectedRow = _selectedIndex / MaxColumns;
                int totalRows = (total + MaxColumns - 1) / MaxColumns;
                int startRow = Math.Max(0, Math.Min(selectedRow - 1, totalRows - MaxVisibleRows));
                startIdx = startRow * MaxColumns;
                visibleCount = Math.Min(maxVisible, total - startIdx);
            }

            int cols = Math.Min(MaxColumns, Math.Max(1, visibleCount));
            int rows = Math.Max(1, (visibleCount + MaxColumns - 1) / MaxColumns);

            int gridWidth = cols * TileWidth + (cols - 1) * TileGap;
            int gridHeight = rows * TileHeight + (rows - 1) * TileGap;

            int minWidth = 380;
            int width = Math.Max(minWidth, OuterPadding * 2 + gridWidth);
            int height = OuterPadding * 2 + HeaderHeight + gridHeight + FooterHeight;
            formSize = new Size(width, height);

            int gridLeft = (width - gridWidth) / 2;
            int gridTop = OuterPadding + HeaderHeight;

            for (int i = 0; i < visibleCount; i++)
            {
                int row = i / MaxColumns;
                int col = i % MaxColumns;
                int x = gridLeft + col * (TileWidth + TileGap);
                int y = gridTop + row * (TileHeight + TileGap);
                _tileRects.Add(new Rectangle(x, y, TileWidth, TileHeight));
                _tileItemIndices.Add(startIdx + i);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitTestTile(e.Location);
            if (hit != _hoverIndex)
            {
                _hoverIndex = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
                return;

            int hit = HitTestTile(e.Location);
            if (hit >= 0 && hit < _items.Count)
            {
                _selectedIndex = hit;
                CloseOverlay(activateSelected: true);
            }
        }

        private int HitTestTile(Point pt)
        {
            for (int i = 0; i < _tileRects.Count; i++)
            {
                if (_tileRects[i].Contains(pt))
                    return _tileItemIndices[i];
            }
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // Background & crisp outer border
            using (var bgBrush = new SolidBrush(BgDark))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }
            using (var borderPen = new Pen(BorderColor, 1.5f))
            {
                g.DrawRectangle(borderPen, 0.5f, 0.5f, Width - 2f, Height - 2f);
            }

            // Header bar: emerald status dot + title + shortcut hint
            using (var dotBrush = new SolidBrush(Emerald))
            {
                g.FillEllipse(dotBrush, OuterPadding, OuterPadding + 7, 9, 9);
            }

            using (var headerFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
            using (var hintFont = new Font("Segoe UI", 8.25f, FontStyle.Regular))
            using (var titleBrush = new SolidBrush(TextPrimary))
            using (var mutedBrush = new SolidBrush(TextMuted))
            {
                string headerText = $"GFN UNCHAINED  •  Windows ({_items.Count})";
                g.DrawString(headerText, headerFont, titleBrush, OuterPadding + 16, OuterPadding + 2);

                string hint = "Tab / Shift+Tab  •  Esc Cancel";
                SizeF hintSize = g.MeasureString(hint, hintFont);
                if (Width - OuterPadding * 2 > hintSize.Width + 210)
                {
                    g.DrawString(hint, hintFont, mutedBrush, Width - OuterPadding - hintSize.Width, OuterPadding + 4);
                }
            }

            // Draw window tiles
            using (var tileTitleFont = new Font("Segoe UI", 8.75f, FontStyle.Regular))
            using (var tileSubFont = new Font("Segoe UI", 7.5f, FontStyle.Regular))
            using (var monogramFont = new Font("Segoe UI", 16f, FontStyle.Bold))
            using (var titleBrush = new SolidBrush(TextPrimary))
            using (var mutedBrush = new SolidBrush(TextMuted))
            using (var emeraldBrush = new SolidBrush(EmeraldSoft))
            using (var centerFormat = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Near,
                Trimming = StringTrimming.EllipsisCharacter
            })
            using (var singleLineFormat = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter
            })
            {
                for (int i = 0; i < _tileRects.Count; i++)
                {
                    int itemIndex = _tileItemIndices[i];
                    if (itemIndex < 0 || itemIndex >= _items.Count)
                        continue;

                    SwitcherWindowItem item = _items[itemIndex];
                    Rectangle rect = _tileRects[i];
                    bool isSelected = itemIndex == _selectedIndex;
                    bool isHovered = itemIndex == _hoverIndex;

                    Color fill = isSelected ? CardSelectedBg : (isHovered ? CardHoverBg : CardBg);
                    using (GraphicsPath cardPath = CreateRoundedRectPath(rect, 8))
                    using (var fillBrush = new SolidBrush(fill))
                    {
                        g.FillPath(fillBrush, cardPath);
                        if (isSelected)
                        {
                            using (var selPen = new Pen(Emerald, 2f))
                                g.DrawPath(selPen, cardPath);
                        }
                        else if (isHovered)
                        {
                            using (var hovPen = new Pen(BorderColor, 1f))
                                g.DrawPath(hovPen, cardPath);
                        }
                    }

                    // Icon
                    int iconX = rect.Left + (rect.Width - IconSize) / 2;
                    int iconY = rect.Top + 14;
                    if (item.IconBitmap != null)
                    {
                        g.DrawImage(item.IconBitmap, iconX, iconY, IconSize, IconSize);
                    }
                    else
                    {
                        var badgeRect = new Rectangle(iconX, iconY, IconSize, IconSize);
                        using (GraphicsPath badgePath = CreateRoundedRectPath(badgeRect, 8))
                        using (var badgeBrush = new SolidBrush(Color.FromArgb(30, 41, 59)))
                        using (var badgePen = new Pen(Color.FromArgb(60, 16, 185, 129), 1f))
                        {
                            g.FillPath(badgeBrush, badgePath);
                            g.DrawPath(badgePen, badgePath);
                        }

                        string letter = !string.IsNullOrWhiteSpace(item.Title)
                            ? item.Title.Trim().Substring(0, 1).ToUpperInvariant()
                            : "W";
                        g.DrawString(letter, monogramFont, emeraldBrush, badgeRect, singleLineFormat);
                    }

                    // Title (up to 2 lines)
                    var titleRect = new RectangleF(rect.Left + 8, iconY + IconSize + 8, rect.Width - 16, 32);
                    g.DrawString(item.Title ?? string.Empty, tileTitleFont, titleBrush, titleRect, centerFormat);

                    // Subtitle (Minimized or process name)
                    string sub = item.IsMinimized ? "Minimized" : (item.ProcessName ?? string.Empty);
                    if (!string.IsNullOrEmpty(sub))
                    {
                        var subRect = new RectangleF(rect.Left + 8, rect.Bottom - 18, rect.Width - 16, 14);
                        g.DrawString(sub, tileSubFont, item.IsMinimized ? emeraldBrush : mutedBrush, subRect, singleLineFormat);
                    }
                }
            }

            // Footer: full selected window title
            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                SwitcherWindowItem selected = _items[_selectedIndex];
                int footerTop = Height - OuterPadding - FooterHeight + 8;
                using (var dividerPen = new Pen(Color.FromArgb(34, 45, 61), 1f))
                {
                    g.DrawLine(dividerPen, OuterPadding, footerTop - 4, Width - OuterPadding, footerTop - 4);
                }
                using (var footerFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
                using (var footerBrush = new SolidBrush(TextPrimary))
                using (var footerFormat = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap,
                    Trimming = StringTrimming.EllipsisCharacter
                })
                {
                    var footerRect = new RectangleF(OuterPadding, footerTop, Width - OuterPadding * 2, FooterHeight - 8);
                    g.DrawString(selected.Title ?? string.Empty, footerFont, footerBrush, footerRect, footerFormat);
                }
            }
        }

        private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static string GetProcessDisplayName(IntPtr hWnd)
        {
            try
            {
                string exePath = TryGetProcessImagePath(hWnd);
                if (!string.IsNullOrEmpty(exePath))
                    return Path.GetFileNameWithoutExtension(exePath);
            }
            catch
            {
            }
            return string.Empty;
        }

        private static string TryGetProcessImagePath(IntPtr hWnd)
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0)
                return null;

            IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
                return null;

            try
            {
                var sb = new StringBuilder(512);
                uint size = (uint)sb.Capacity;
                if (NativeMethods.QueryFullProcessImageName(hProc, 0, sb, ref size))
                    return sb.ToString();
            }
            finally
            {
                NativeMethods.CloseHandle(hProc);
            }

            return null;
        }

        private static Bitmap TryExtractWindowIconBitmap(IntPtr hWnd)
        {
            try
            {
                IntPtr hIcon = QueryWindowIconHandle(hWnd);
                if (hIcon != IntPtr.Zero)
                {
                    using (Icon ico = Icon.FromHandle(hIcon))
                    {
                        return ico.ToBitmap();
                    }
                }

                string exePath = TryGetProcessImagePath(hWnd);
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    using (Icon assoc = Icon.ExtractAssociatedIcon(exePath))
                    {
                        if (assoc != null)
                            return assoc.ToBitmap();
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static IntPtr QueryWindowIconHandle(IntPtr hWnd)
        {
            IntPtr hIcon = IntPtr.Zero;

            if (NativeMethods.SendMessageTimeout(
                    hWnd,
                    NativeMethods.WM_GETICON,
                    (IntPtr)NativeMethods.ICON_BIG,
                    IntPtr.Zero,
                    NativeMethods.SMTO_ABORTIFHUNG,
                    50,
                    out hIcon) != IntPtr.Zero && hIcon != IntPtr.Zero)
            {
                return hIcon;
            }

            if (NativeMethods.SendMessageTimeout(
                    hWnd,
                    NativeMethods.WM_GETICON,
                    (IntPtr)NativeMethods.ICON_SMALL2,
                    IntPtr.Zero,
                    NativeMethods.SMTO_ABORTIFHUNG,
                    50,
                    out hIcon) != IntPtr.Zero && hIcon != IntPtr.Zero)
            {
                return hIcon;
            }

            if (NativeMethods.SendMessageTimeout(
                    hWnd,
                    NativeMethods.WM_GETICON,
                    (IntPtr)NativeMethods.ICON_SMALL,
                    IntPtr.Zero,
                    NativeMethods.SMTO_ABORTIFHUNG,
                    50,
                    out hIcon) != IntPtr.Zero && hIcon != IntPtr.Zero)
            {
                return hIcon;
            }

            hIcon = NativeMethods.GetClassLongPtr(hWnd, NativeMethods.GCLP_HICON);
            if (hIcon != IntPtr.Zero)
                return hIcon;

            return NativeMethods.GetClassLongPtr(hWnd, NativeMethods.GCLP_HICONSM);
        }

        private void ClearItems()
        {
            foreach (SwitcherWindowItem item in _items)
                item.Dispose();
            _items.Clear();
            _tileRects.Clear();
            _tileItemIndices.Clear();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _altWatchdog?.Stop();
                _altWatchdog?.Dispose();
                ClearItems();
            }
            base.Dispose(disposing);
        }
    }
}
#endif
