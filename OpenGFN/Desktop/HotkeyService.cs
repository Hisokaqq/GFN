using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
#if NETFRAMEWORK
using System.Windows.Forms;
#endif
using OpenGFN.AI;
using OpenGFN.Core;

namespace OpenGFN.Desktop
{
    internal enum SessionHotkeyAction
    {
        None = 0,
        CloseActiveWindow,
        ToggleDesktop,
        SwitchWindow,
        OpenStartMenu,
        EmergencyStopAi,
        AltTabNext,
        AltTabPrevious
    }

    internal enum SwitcherModifier
    {
        None = 0,
        Alt = 1,
        Ctrl = 2
    }

    /// <summary>
    /// Built-in low-level keyboard remapper replacing SalsaNOW's 4 helper binaries
    /// (ctrl_tab.exe, ToggleDesktop.exe, CtrlF4.exe, WindowsMenuToggle.exe) plus
    /// native-feel dark WinForms Alt+Tab / Ctrl+Tab window switcher and Local AI Emergency Stop:
    /// - Alt + Tab        -> Open dark window-switcher overlay && cycle forward (Shift = reverse)
    /// - Ctrl + Tab       -> Open dark window-switcher overlay && cycle forward (Shift = reverse while open)
    /// - Ctrl + F4        -> Close active window (Alt + F4 replacement)
    /// - Ctrl + L         -> Show / Toggle Desktop (Win + D replacement)
    /// - Ctrl + Win       -> Open Start Menu (Win key replacement)
    /// - Ctrl + Alt + Esc -> Emergency Stop Local AI Desktop GUI automation && disable Full Auto
    /// </summary>
    internal sealed class HotkeyService : IDisposable
    {
        internal sealed class SwitchableWindowInfo
        {
            public IntPtr Hwnd { get; set; }
            public string Title { get; set; }
            public bool IsMinimized { get; set; }
        }

        private const int VK_TAB = 0x09;
        private const int VK_RETURN = 0x0D;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12; // Alt
        private const int VK_ESCAPE = 0x1B;
        private const int VK_LEFT = 0x25;
        private const int VK_UP = 0x26;
        private const int VK_RIGHT = 0x27;
        private const int VK_DOWN = 0x28;
        private const int VK_L = 0x4C;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_F4 = 0x73;
        private const int VK_LCONTROL = 0xA2;
        private const int VK_RCONTROL = 0xA3;
        private const int VK_LMENU = 0xA4;
        private const int VK_RMENU = 0xA5;

        private static readonly HashSet<string> ExcludedWindowClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman",
            "WorkerW",
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow",
            "DV2ControlHost",
            "Windows.UI.Core.CoreWindow",
            "EdgeUiInputTopWndClass",
            "NativeHWNDHost",
            "NvContainerWindowClass"
        };

        private static readonly HashSet<string> ExcludedWindowTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "StartHookWindow",
            "CustomExplorer",
            "Program Manager"
        };

        private readonly string _baseDirectory;
        private readonly bool _emergencyStopOnly;

        public HotkeyService(string baseDirectory = null, bool emergencyStopOnly = false)
        {
            _baseDirectory = baseDirectory;
            _emergencyStopOnly = emergencyStopOnly;
        }

#if NETFRAMEWORK
        private Thread _hookThread;
        private IntPtr _hookHandle;
        private NativeMethods.LowLevelKeyboardProc _procDelegate;
        private ApplicationContext _appContext;
        private WindowSwitcherController _switcherController;
        private volatile int _activeSwitcherModifier;
#endif

        public void Start()
        {
#if NETFRAMEWORK
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || _hookThread != null)
                return;

            if (!_emergencyStopOnly)
            {
                _switcherController = new WindowSwitcherController(
                    onSessionClosed: () => _activeSwitcherModifier = (int)SwitcherModifier.None,
                    isModifierHeldByHook: () => _activeSwitcherModifier != (int)SwitcherModifier.None);
                _switcherController.Start();
            }

            _hookThread = new Thread(RunHookLoop)
            {
                IsBackground = true,
                Name = "OpenGFN Hotkey Hook"
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            Logger.Info(_emergencyStopOnly
                ? "Local AI Emergency Stop hotkey active (Ctrl+Alt+Esc)."
                : "Session hotkeys active (Alt+Tab, Ctrl+Tab, Ctrl+F4, Ctrl+L, Ctrl+Win, Emergency Stop Ctrl+Alt+Esc).");
#endif
        }

        /// <summary>
        /// Pure hotkey classification function (unit-testable without Win32 hooks).
        /// </summary>
        public static SessionHotkeyAction ClassifyKeyDown(
            uint vkCode,
            bool ctrlDown,
            bool altDown,
            bool shiftDown,
            bool winDown)
        {
            // Global Local AI Emergency Stop: Ctrl+Alt+Esc (always recognized regardless of Shift)
            if (ctrlDown && altDown && !winDown && vkCode == VK_ESCAPE)
                return SessionHotkeyAction.EmergencyStopAi;

            // Alt+Tab / Alt+Shift+Tab window switcher (ignore Ctrl+Alt / AltGr)
            if (!ctrlDown && altDown && !winDown && vkCode == VK_TAB)
                return shiftDown ? SessionHotkeyAction.AltTabPrevious : SessionHotkeyAction.AltTabNext;

            if (!ctrlDown || altDown)
                return SessionHotkeyAction.None;

            if ((vkCode == VK_LWIN || vkCode == VK_RWIN) && !shiftDown)
                return SessionHotkeyAction.OpenStartMenu;

            if (winDown && !shiftDown && vkCode == VK_CONTROL)
                return SessionHotkeyAction.OpenStartMenu;

            if (winDown)
                return SessionHotkeyAction.None;

            if (vkCode == VK_F4 && !shiftDown)
                return SessionHotkeyAction.CloseActiveWindow;

            if (vkCode == VK_L && !shiftDown)
                return SessionHotkeyAction.ToggleDesktop;

            if (vkCode == VK_TAB && !shiftDown)
                return SessionHotkeyAction.SwitchWindow;

            return SessionHotkeyAction.None;
        }

        /// <summary>
        /// Returns true if vkCode corresponds to any Alt key (VK_MENU, VK_LMENU, VK_RMENU).
        /// </summary>
        public static bool IsAltKey(uint vkCode)
        {
            return vkCode == VK_MENU || vkCode == VK_LMENU || vkCode == VK_RMENU;
        }

        /// <summary>
        /// Returns true if vkCode corresponds to any Control key (VK_CONTROL, VK_LCONTROL, VK_RCONTROL).
        /// </summary>
        public static bool IsCtrlKey(uint vkCode)
        {
            return vkCode == VK_CONTROL || vkCode == VK_LCONTROL || vkCode == VK_RCONTROL;
        }

        /// <summary>
        /// Returns true when releasing vkCode should commit the active switcher session.
        /// </summary>
        public static bool IsReleaseForActiveSwitcher(SwitcherModifier activeModifier, uint vkCode)
        {
            if (activeModifier == SwitcherModifier.Alt)
                return IsAltKey(vkCode);
            if (activeModifier == SwitcherModifier.Ctrl)
                return IsCtrlKey(vkCode);
            return false;
        }

        /// <summary>
        /// Pure selection helper for the first Alt+Tab / Ctrl+Tab press.
        /// </summary>
        public static int ComputeInitialSwitcherIndex(int windowCount, int foregroundIndex, bool reverse)
        {
            if (windowCount <= 0)
                return -1;
            if (windowCount == 1)
                return 0;

            if (foregroundIndex >= 0 && foregroundIndex < windowCount)
            {
                return reverse
                    ? (foregroundIndex - 1 + windowCount) % windowCount
                    : (foregroundIndex + 1) % windowCount;
            }

            return reverse ? windowCount - 1 : 0;
        }

        /// <summary>
        /// Pure selection helper for subsequent Tab / Shift+Tab / arrow steps.
        /// </summary>
        public static int ComputeNextSwitcherIndex(int currentIndex, int windowCount, bool reverse)
        {
            if (windowCount <= 0)
                return -1;

            if (currentIndex < 0 || currentIndex >= windowCount)
                return reverse ? windowCount - 1 : 0;

            return reverse
                ? (currentIndex - 1 + windowCount) % windowCount
                : (currentIndex + 1) % windowCount;
        }

        /// <summary>
        /// Pure window eligibility filter matching Windows Alt+Tab rules plus GFN shell exclusions.
        /// </summary>
        public static bool ShouldIncludeWindow(
            string className,
            string title,
            bool isVisible,
            bool isMinimized,
            bool isCloaked,
            long exStyle,
            int width,
            int height,
            bool hasVisibleTitledOwner = false)
        {
            if (!isVisible || isCloaked)
                return false;

            if (string.IsNullOrWhiteSpace(title))
                return false;

            if (!string.IsNullOrEmpty(className) && ExcludedWindowClasses.Contains(className))
                return false;

            if (ExcludedWindowTitles.Contains(title.Trim()))
                return false;

            bool isToolWindow = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool isAppWindow = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
            bool isNoActivate = (exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0;

            if (isToolWindow)
                return false;

            if (isNoActivate && !isAppWindow)
                return false;

            // Skip owned dialogs (e.g. Find/Save As) when their owner is already a visible titled app window,
            // unless the owned window explicitly opts in via WS_EX_APPWINDOW.
            if (hasVisibleTitledOwner && !isAppWindow)
                return false;

            if (!isMinimized && (width <= 0 || height <= 0))
                return false;

            return true;
        }

#if NETFRAMEWORK
        private void RunHookLoop()
        {
            _procDelegate = HookCallback;
            IntPtr hModule = NativeMethods.GetModuleHandle(null);
            _hookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _procDelegate, hModule, 0);

            if (_hookHandle == IntPtr.Zero)
            {
                Logger.Warn("Could not install session hotkey hook.");
                return;
            }

            _appContext = new ApplicationContext();
            Application.Run(_appContext);

            if (_hookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                bool isKeyDown = msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN;
                bool isKeyUp = msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP;

                if (isKeyUp)
                {
                    var upInfo = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    var activeMod = (SwitcherModifier)_activeSwitcherModifier;
                    if (activeMod != SwitcherModifier.None && IsReleaseForActiveSwitcher(activeMod, upInfo.vkCode))
                    {
                        _activeSwitcherModifier = (int)SwitcherModifier.None;
                        _switcherController?.PostCommit();
                    }
                }
                else if (isKeyDown)
                {
                    var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    bool ctrl = (NativeMethods.GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 ||
                                (NativeMethods.GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0 ||
                                (NativeMethods.GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0;
                    bool alt = (info.flags & NativeMethods.LLKHF_ALTDOWN) != 0 ||
                               (NativeMethods.GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ||
                               (NativeMethods.GetAsyncKeyState(VK_LMENU) & 0x8000) != 0 ||
                               (NativeMethods.GetAsyncKeyState(VK_RMENU) & 0x8000) != 0;
                    bool shift = (NativeMethods.GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    bool win = (NativeMethods.GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 ||
                               (NativeMethods.GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

                    SessionHotkeyAction action = ClassifyKeyDown(info.vkCode, ctrl, alt, shift, win);
                    if (action == SessionHotkeyAction.EmergencyStopAi)
                    {
                        if (_activeSwitcherModifier != (int)SwitcherModifier.None)
                        {
                            _activeSwitcherModifier = (int)SwitcherModifier.None;
                            _switcherController?.PostCancel();
                        }
                        ThreadPool.QueueUserWorkItem(_ => DesktopAutomationEngine.TriggerEmergencyStop(_baseDirectory));
                        return (IntPtr)1;
                    }

                    if (!_emergencyStopOnly && Settings.Current.SessionHotkeysEnabled)
                    {
                        if (action == SessionHotkeyAction.AltTabNext || action == SessionHotkeyAction.AltTabPrevious)
                        {
                            _activeSwitcherModifier = (int)SwitcherModifier.Alt;
                            _switcherController?.PostStep(action == SessionHotkeyAction.AltTabPrevious, "Alt+Tab");
                            return (IntPtr)1;
                        }

                        if (action == SessionHotkeyAction.SwitchWindow)
                        {
                            _activeSwitcherModifier = (int)SwitcherModifier.Ctrl;
                            _switcherController?.PostStep(reverse: false, "Ctrl+Tab");
                            return (IntPtr)1;
                        }

                        var activeMod = (SwitcherModifier)_activeSwitcherModifier;
                        if (activeMod != SwitcherModifier.None)
                        {
                            // While Ctrl+Tab switcher is open, also allow Ctrl+Shift+Tab to cycle backwards.
                            if (activeMod == SwitcherModifier.Ctrl && ctrl && !alt && !win && info.vkCode == VK_TAB)
                            {
                                _switcherController?.PostStep(reverse: shift, "Ctrl+Tab");
                                return (IntPtr)1;
                            }

                            if (info.vkCode == VK_ESCAPE)
                            {
                                _activeSwitcherModifier = (int)SwitcherModifier.None;
                                _switcherController?.PostCancel();
                                return (IntPtr)1;
                            }

                            if (info.vkCode == VK_RETURN)
                            {
                                _activeSwitcherModifier = (int)SwitcherModifier.None;
                                _switcherController?.PostCommit();
                                return (IntPtr)1;
                            }

                            if (info.vkCode == VK_RIGHT || info.vkCode == VK_DOWN)
                            {
                                _switcherController?.PostStep(reverse: false, activeMod == SwitcherModifier.Alt ? "Alt+Tab" : "Ctrl+Tab");
                                return (IntPtr)1;
                            }

                            if (info.vkCode == VK_LEFT || info.vkCode == VK_UP)
                            {
                                _switcherController?.PostStep(reverse: true, activeMod == SwitcherModifier.Alt ? "Alt+Tab" : "Ctrl+Tab");
                                return (IntPtr)1;
                            }

                            // Failsafe recovery if a modifier key-up event was ever dropped before another normal key press.
                            if (activeMod == SwitcherModifier.Alt && msg == NativeMethods.WM_KEYDOWN && !alt && !IsAltKey(info.vkCode))
                            {
                                _activeSwitcherModifier = (int)SwitcherModifier.None;
                                _switcherController?.PostCommit();
                            }
                            else if (activeMod == SwitcherModifier.Ctrl && !ctrl && !IsCtrlKey(info.vkCode))
                            {
                                _activeSwitcherModifier = (int)SwitcherModifier.None;
                                _switcherController?.PostCommit();
                            }
                        }

                        if (action != SessionHotkeyAction.None)
                        {
                            IntPtr overlayHwnd = _switcherController != null ? _switcherController.OverlayHandle : IntPtr.Zero;
                            ThreadPool.QueueUserWorkItem(_ => ExecuteAction(action, overlayHwnd));
                            return (IntPtr)1;
                        }
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
#endif

        private static void ExecuteAction(SessionHotkeyAction action, IntPtr excludeHwnd)
        {
            try
            {
                switch (action)
                {
                    case SessionHotkeyAction.CloseActiveWindow:
                        IntPtr fg = NativeMethods.GetForegroundWindow();
                        if (fg != IntPtr.Zero && !IsDesktopShellWindow(fg))
                            NativeMethods.PostMessage(fg, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        break;

                    case SessionHotkeyAction.ToggleDesktop:
                        Type shellType = Type.GetTypeFromProgID("Shell.Application");
                        if (shellType != null)
                        {
                            object shell = Activator.CreateInstance(shellType);
                            shellType.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
                        }
                        break;

                    case SessionHotkeyAction.OpenStartMenu:
                        IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
                        if (tray != IntPtr.Zero)
                            NativeMethods.PostMessage(tray, NativeMethods.WM_SYSCOMMAND, (IntPtr)NativeMethods.SC_TASKLIST, IntPtr.Zero);
                        break;

                    case SessionHotkeyAction.SwitchWindow:
                        CycleTopLevelWindow(excludeHwnd);
                        break;
                }
            }
            catch
            {
                // Ignore transient window state errors.
            }
        }

        private static bool IsDesktopShellWindow(IntPtr hWnd)
        {
            var sb = new StringBuilder(128);
            NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
            string cls = sb.ToString();
            return cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
                   cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase);
        }

        internal static List<SwitchableWindowInfo> EnumSwitchableWindows(IntPtr excludeHwnd)
        {
            var windows = new List<SwitchableWindowInfo>();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return windows;

            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == IntPtr.Zero || hWnd == excludeHwnd)
                    return true;

                bool visible = NativeMethods.IsWindowVisible(hWnd);
                if (!visible)
                    return true;

                int textLen = NativeMethods.GetWindowTextLength(hWnd);
                if (textLen <= 0)
                    return true;

                var titleSb = new StringBuilder(Math.Min(textLen + 1, 512));
                if (NativeMethods.GetWindowText(hWnd, titleSb, titleSb.Capacity) <= 0)
                    return true;
                string title = titleSb.ToString();

                var classSb = new StringBuilder(128);
                NativeMethods.GetClassName(hWnd, classSb, classSb.Capacity);
                string className = classSb.ToString();

                long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                bool isMinimized = NativeMethods.IsIconic(hWnd);

                bool isCloaked = false;
                try
                {
                    int cloaked = 0;
                    if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0)
                        isCloaked = cloaked != 0;
                }
                catch
                {
                }

                // Check direct owner: only filter out child/modal dialogs whose owner is itself a visible titled window.
                // This avoids dropping real apps (Steam, Chrome, Electron) that have visible tooltips or helper popups.
                bool hasVisibleTitledOwner = false;
                IntPtr owner = NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER);
                if (owner != IntPtr.Zero &&
                    owner != hWnd &&
                    NativeMethods.IsWindowVisible(owner) &&
                    NativeMethods.GetWindowTextLength(owner) > 0)
                {
                    hasVisibleTitledOwner = true;
                }

                NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect);

                if (!ShouldIncludeWindow(
                        className,
                        title,
                        visible,
                        isMinimized,
                        isCloaked,
                        exStyle,
                        rect.Width,
                        rect.Height,
                        hasVisibleTitledOwner))
                {
                    return true;
                }

                windows.Add(new SwitchableWindowInfo
                {
                    Hwnd = hWnd,
                    Title = title,
                    IsMinimized = isMinimized
                });

                return true;
            }, IntPtr.Zero);

            return windows;
        }

        internal static bool ActivateWindow(IntPtr hWnd)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
                hWnd == IntPtr.Zero ||
                !NativeMethods.IsWindow(hWnd))
            {
                return false;
            }

            try
            {
                if (NativeMethods.IsIconic(hWnd))
                    NativeMethods.ShowWindow(hWnd, NativeMethods.SW_RESTORE);

                NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);

                IntPtr fg = NativeMethods.GetForegroundWindow();
                uint curThread = NativeMethods.GetCurrentThreadId();
                uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
                uint targetThread = NativeMethods.GetWindowThreadProcessId(hWnd, out _);

                bool attachedFg = false;
                bool attachedTarget = false;
                try
                {
                    if (fgThread != 0 && fgThread != curThread)
                        attachedFg = NativeMethods.AttachThreadInput(curThread, fgThread, true);
                    if (targetThread != 0 && targetThread != curThread && targetThread != fgThread)
                        attachedTarget = NativeMethods.AttachThreadInput(curThread, targetThread, true);

                    NativeMethods.BringWindowToTop(hWnd);
                    NativeMethods.SetForegroundWindow(hWnd);
                    NativeMethods.SetActiveWindow(hWnd);
                }
                finally
                {
                    if (attachedTarget)
                        NativeMethods.AttachThreadInput(curThread, targetThread, false);
                    if (attachedFg)
                        NativeMethods.AttachThreadInput(curThread, fgThread, false);
                }

                if (NativeMethods.GetForegroundWindow() != hWnd)
                {
                    NativeMethods.SwitchToThisWindow(hWnd, true);
                }

                return NativeMethods.GetForegroundWindow() == hWnd;
            }
            catch
            {
                return false;
            }
        }

        private static void CycleTopLevelWindow(IntPtr excludeHwnd)
        {
            List<SwitchableWindowInfo> windows = EnumSwitchableWindows(excludeHwnd);
            if (windows.Count == 0)
                return;

            IntPtr current = NativeMethods.GetForegroundWindow();
            int idx = -1;
            if (current != IntPtr.Zero)
            {
                for (int i = 0; i < windows.Count; i++)
                {
                    if (windows[i].Hwnd == current)
                    {
                        idx = i;
                        break;
                    }
                }

                if (idx < 0)
                {
                    IntPtr rootOwner = NativeMethods.GetAncestor(current, NativeMethods.GA_ROOTOWNER);
                    IntPtr owner = NativeMethods.GetWindow(current, NativeMethods.GW_OWNER);
                    for (int i = 0; i < windows.Count; i++)
                    {
                        if (windows[i].Hwnd == rootOwner || windows[i].Hwnd == owner)
                        {
                            idx = i;
                            break;
                        }
                    }
                }
            }

            int nextIdx = ComputeInitialSwitcherIndex(windows.Count, idx, reverse: false);
            if (nextIdx >= 0 && nextIdx < windows.Count)
            {
                ActivateWindow(windows[nextIdx].Hwnd);
            }
        }

        public void Dispose()
        {
#if NETFRAMEWORK
            _activeSwitcherModifier = (int)SwitcherModifier.None;
            try
            {
                _appContext?.ExitThread();
            }
            catch
            {
            }
            try
            {
                _switcherController?.Dispose();
            }
            catch
            {
            }
#endif
        }
    }
}
