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
        EmergencyStopAi
    }

    /// <summary>
    /// Built-in low-level keyboard remapper replacing SalsaNOW's 4 helper binaries
    /// (ctrl_tab.exe, ToggleDesktop.exe, CtrlF4.exe, WindowsMenuToggle.exe) plus
    /// global Local AI Emergency Stop hotkey:
    /// - Ctrl + F4       -> Close active window (Alt + F4 replacement)
    /// - Ctrl + L        -> Show / Toggle Desktop (Win + D replacement)
    /// - Ctrl + Tab      -> Cycle visible top-level windows (Alt + Tab replacement)
    /// - Ctrl + Win      -> Open Start Menu (Win key replacement)
    /// - Ctrl + Alt + Esc -> Emergency Stop Local AI Desktop GUI automation && disable Full Auto
    /// </summary>
    internal sealed class HotkeyService : IDisposable
    {
        private const int VK_TAB = 0x09;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12; // Alt
        private const int VK_SHIFT = 0x10;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_L = 0x4C;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_F4 = 0x73;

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
#endif

        public void Start()
        {
#if NETFRAMEWORK
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || _hookThread != null)
                return;

            _hookThread = new Thread(RunHookLoop)
            {
                IsBackground = true,
                Name = "OpenGFN Hotkey Hook"
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();
            Logger.Info(_emergencyStopOnly
                ? "Local AI Emergency Stop hotkey active (Ctrl+Alt+Esc)."
                : "Session hotkeys active (Ctrl+F4, Ctrl+L, Ctrl+Tab, Ctrl+Win, Emergency Stop Ctrl+Alt+Esc).");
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
#endif

#if NETFRAMEWORK
        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 &&
                (wParam == (IntPtr)NativeMethods.WM_KEYDOWN || wParam == (IntPtr)NativeMethods.WM_SYSKEYDOWN))
            {
                var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                bool ctrl = (NativeMethods.GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                bool alt = (NativeMethods.GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                bool shift = (NativeMethods.GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                bool win = (NativeMethods.GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 ||
                           (NativeMethods.GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

                SessionHotkeyAction action = ClassifyKeyDown(info.vkCode, ctrl, alt, shift, win);
                if (action == SessionHotkeyAction.EmergencyStopAi)
                {
                    ThreadPool.QueueUserWorkItem(_ => DesktopAutomationEngine.TriggerEmergencyStop(_baseDirectory));
                    return (IntPtr)1;
                }

                if (!_emergencyStopOnly &&
                    Settings.Current.SessionHotkeysEnabled &&
                    action != SessionHotkeyAction.None)
                {
                    ThreadPool.QueueUserWorkItem(_ => ExecuteAction(action));
                    return (IntPtr)1;
                }
            }

            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
#endif

        private static void ExecuteAction(SessionHotkeyAction action)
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
                        CycleTopLevelWindow();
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

        private static void CycleTopLevelWindow()
        {
            var windows = new List<IntPtr>();
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd) || IsDesktopShellWindow(hWnd))
                    return true;

                var title = new StringBuilder(256);
                if (NativeMethods.GetWindowText(hWnd, title, title.Capacity) > 0)
                    windows.Add(hWnd);

                return true;
            }, IntPtr.Zero);

            if (windows.Count < 2)
                return;

            IntPtr current = NativeMethods.GetForegroundWindow();
            int idx = windows.IndexOf(current);
            IntPtr next = windows[(idx + 1) % windows.Count];

            if (NativeMethods.IsIconic(next))
                NativeMethods.ShowWindow(next, NativeMethods.SW_RESTORE);
            NativeMethods.SetForegroundWindow(next);
        }

        public void Dispose()
        {
#if NETFRAMEWORK
            try
            {
                _appContext?.ExitThread();
            }
            catch
            {
            }
#endif
        }
    }
}
