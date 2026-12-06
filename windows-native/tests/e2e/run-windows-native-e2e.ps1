<#
.SYNOPSIS
    Real-desktop end-to-end verification suite for the pure Windows native PressInsert WPF client.

.DESCRIPTION
    Builds (unless -SkipBuild) and stages the PressInsert Release output to %TEMP%, launches the
    real WPF application in isolated E2E mode (temp PRESSINSERT_DATA_DIR, PRESSINSERT_DESKTOP_E2E=1,
    PRESSINSERT_E2E_ENABLE_DIRECT_INSERT=1, PI_ALLOW_INJECTED_DIRECT_INSERT=1,
    PRESSINSERT_E2E_TARGET_STATE_FILE), and launches two independent native WinForms target windows
    via InsertionTargetHost.ps1 (Target A accepts text + CF_HDROP; Target B rejects CF_HDROP).

    Verifies all 10 end-to-end scenarios:
      Step 1: Real WPF app + Target A + Target B startup & UIA readiness
      Step 2: Custom library creation + Text, URL, File/Image (real PNG), and Text Template creation
      Step 3: Ordered Multi-Select (Ctrl+Click) + Enter insertion into Target A
      Step 4: Quick Insert combo (intro_a+pic_f), InputIndicatorPreview check & Text + CF_HDROP paste
      Step 5: Target B CF_HDROP rejection ([FILE_REJECTED]) + Missing File clean skip
      Step 6: Direct Insert (--, =-, *-) in real focused Target A via hardware keystrokes
      Step 7: Direct Insert Text Template (--tpl_greet) + detached TemplateVariablesWindow + whitespace preservation
      Step 8: Target switch A -> B -> A (inactive untouched) + Global Hotkey Ctrl+Alt+I capturing Target B without override file
      Step 9: Original clipboard restoration after every paste + SQLite pi.db persistence across cold restart
      Step 10: Optional full-window PNG screenshots (Light, Dark, Quick Insert overlay, TemplateVariablesWindow) + log check
#>
param(
    [string]$Configuration = "Release",
    [switch]$SkipBuild,
    [string]$ScreenshotDir = "",
    [switch]$NonInteractiveSmokeOnly,
    [switch]$KeepTempOnFailure
)

$ErrorActionPreference = "Stop"

# Compile pure Win32 NativeDriver and enable PerMonitorV2 DPI awareness BEFORE loading
# UIAutomationClient / System.Windows.Forms / System.Drawing so Windows never locks this runner
# into a DPI-unaware or System-Aware coordinate space on 4K HiDPI / multi-DPI desktops.
if (-not ("PressInsertE2E.NativeDriver" -as [type])) {
    $nativeRefs = if ($PSVersionTable.PSEdition -eq "Core") {
        @("System.Threading.Thread")
    } else {
        @()
    }
    Add-Type -ReferencedAssemblies $nativeRefs -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PressInsertE2E
{
    public static class NativeDriver
    {
        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;
        private const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        public const ushort VK_BACK = 0x08;
        public const ushort VK_RETURN = 0x0D;
        public const ushort VK_SHIFT = 0x10;
        public const ushort VK_CONTROL = 0x11;
        public const ushort VK_MENU = 0x12;
        public const ushort VK_ESCAPE = 0x1B;
        public const ushort VK_LSHIFT = 0xA0;
        public const ushort VK_RSHIFT = 0xA1;
        public const ushort VK_LCONTROL = 0xA2;
        public const ushort VK_RCONTROL = 0xA3;
        public const ushort VK_LMENU = 0xA4;
        public const ushort VK_RMENU = 0xA5;
        public const ushort VK_I = 0x49;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDpiAwarenessContext();

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern short VkKeyScanW(char ch);

        [DllImport("user32.dll")]
        private static extern short VkKeyScanExW(char ch, IntPtr dwhkl);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        public static string EnablePerMonitorDpiV2()
        {
            int before = -1;
            bool setV2Ok = false;
            bool setV1Ok = false;
            int after = -1;
            uint sysDpi = 96;
            try
            {
                before = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
                setV2Ok = SetProcessDpiAwarenessContext(new IntPtr(-4));
                if (!setV2Ok)
                {
                    setV1Ok = SetProcessDpiAwarenessContext(new IntPtr(-3));
                }
                after = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
                sysDpi = GetDpiForSystem();
            }
            catch
            {
                // Ignore if already set or unavailable on host OS.
            }
            int[] vs = GetVirtualScreenBounds();
            return string.Format("BeforeAwareness={0} SetV2Ok={1} SetV1FallbackOk={2} AfterAwareness={3} SystemDpi={4} VirtualScreen=({5},{6},{7}x{8})",
                before, setV2Ok, setV1Ok, after, sysDpi, vs[0], vs[1], vs[2], vs[3]);
        }

        public static string GetWindowDpiInfo(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return "invalid";
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                int awareness = GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd));
                return string.Format("WindowDpi={0} Awareness={1}", dpi, awareness);
            }
            catch
            {
                return "unavailable";
            }
        }

        public static int[] GetVirtualScreenBounds()
        {
            int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            return new int[] { x, y, w, h };
        }

        public static string GetForegroundKeyboardLayoutHex()
        {
            IntPtr fg = GetForegroundWindow();
            uint dummyPid;
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummyPid) : 0;
            IntPtr hkl = fgTid != 0 ? GetKeyboardLayout(fgTid) : GetKeyboardLayout(0);
            if (hkl == IntPtr.Zero) hkl = GetKeyboardLayout(0);
            return "0x" + hkl.ToInt64().ToString("X");
        }

        public static string GetWindowTitle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return string.Empty;
            StringBuilder sb = new StringBuilder(512);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool fAltTab);

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDesktop(uint dwThreadId);

        [DllImport("user32.dll")]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, uint nLength, out uint lpnLengthNeeded);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessageW(IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private static string GetDesktopName(IntPtr hDesk)
        {
            if (hDesk == IntPtr.Zero) return string.Empty;
            byte[] buf = new byte[256];
            uint needed = 0;
            if (!GetUserObjectInformationW(hDesk, 2, buf, (uint)buf.Length, out needed) || needed < 2)
            {
                return string.Empty;
            }
            return Encoding.Unicode.GetString(buf, 0, (int)needed - 2);
        }

        public static string[] GetDesktopDiagnostics()
        {
            string threadDesk = GetDesktopName(GetThreadDesktop(GetCurrentThreadId()));
            string inputDesk = string.Empty;
            IntPtr hInput = OpenInputDesktop(0, false, 0x0001);
            if (hInput != IntPtr.Zero)
            {
                try
                {
                    inputDesk = GetDesktopName(hInput);
                }
                finally
                {
                    CloseDesktop(hInput);
                }
            }
            bool isInteractive = !string.IsNullOrEmpty(threadDesk) &&
                string.Equals(threadDesk, inputDesk, StringComparison.OrdinalIgnoreCase);
            return new string[] { threadDesk, inputDesk, isInteractive ? "true" : "false" };
        }

        public static void InvokePatternAsync(object invokePattern)
        {
            if (invokePattern == null) return;
            Thread t = new Thread(delegate()
            {
                try
                {
                    System.Reflection.MethodInfo m = invokePattern.GetType().GetMethod("Invoke");
                    if (m != null) m.Invoke(invokePattern, null);
                }
                catch
                {
                    // Ignore modal-close UIA timeout after dialog already opened.
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public static bool SendClientClick(IntPtr hwnd, int screenX, int screenY)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            POINT pt = new POINT { X = screenX, Y = screenY };
            if (!ScreenToClient(hwnd, ref pt)) return false;
            IntPtr lParam = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
            const uint WM_LBUTTONDOWN = 0x0201;
            const uint WM_LBUTTONUP = 0x0202;
            const uint MK_LBUTTON = 0x0001;
            PostMessageW(hwnd, WM_LBUTTONDOWN, (UIntPtr)MK_LBUTTON, lParam);
            Thread.Sleep(40);
            PostMessageW(hwnd, WM_LBUTTONUP, UIntPtr.Zero, lParam);
            return true;
        }

        public static bool ForceForeground(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

            if (GetForegroundWindow() == hwnd) return true;

            // Ensure this console thread has a Win32 message queue so AttachThreadInput succeeds.
            MSG dummy;
            PeekMessageW(out dummy, IntPtr.Zero, 0, 0, 0);

            IntPtr currentFg = GetForegroundWindow();
            uint callerTid = GetCurrentThreadId();
            uint dummyPid;
            uint fgTid = currentFg != IntPtr.Zero ? GetWindowThreadProcessId(currentFg, out dummyPid) : 0;
            uint targetTid = GetWindowThreadProcessId(hwnd, out dummyPid);

            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (fgTid != 0 && fgTid != callerTid)
                {
                    attachedFg = AttachThreadInput(callerTid, fgTid, true);
                }
                if (targetTid != 0 && targetTid != callerTid && targetTid != fgTid)
                {
                    attachedTarget = AttachThreadInput(callerTid, targetTid, true);
                }

                if (IsIconic(hwnd))
                {
                    ShowWindow(hwnd, SW_RESTORE);
                }
                else
                {
                    ShowWindow(hwnd, SW_SHOW);
                }

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(callerTid, targetTid, false);
                if (attachedFg) AttachThreadInput(callerTid, fgTid, false);
            }

            if (GetForegroundWindow() == hwnd) return true;

            // Fallback: send a brief ALT tap to satisfy Windows foreground lock, then SwitchToThisWindow + SetForegroundWindow.
            SendOneKey(VK_LMENU, false);
            Thread.Sleep(15);
            SendOneKey(VK_LMENU, true);
            Thread.Sleep(20);
            SwitchToThisWindow(hwnd, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            Thread.Sleep(40);

            if (GetForegroundWindow() == hwnd) return true;

            // Final fallback: brief topmost bounce + click titlebar safe area (non-button).
            const uint SWP_NOMOVE = 0x0002;
            const uint SWP_NOSIZE = 0x0001;
            const uint SWP_SHOWWINDOW = 0x0040;
            SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetForegroundWindow(hwnd);
            Thread.Sleep(40);

            return GetForegroundWindow() == hwnd;
        }

        private static INPUT BuildKeyInput(ushort vk, bool keyUp)
        {
            INPUT inp = new INPUT();
            inp.type = INPUT_KEYBOARD;
            inp.U.ki.wVk = vk;
            inp.U.ki.wScan = (ushort)MapVirtualKeyW(vk, 0);
            inp.U.ki.dwFlags = keyUp ? KEYEVENTF_KEYUP : 0;
            inp.U.ki.time = 0;
            inp.U.ki.dwExtraInfo = IntPtr.Zero;
            return inp;
        }

        private static void SendOneKey(ushort vk, bool keyUp)
        {
            INPUT[] arr = new INPUT[1];
            arr[0] = BuildKeyInput(vk, keyUp);
            SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void ReleaseAllModifiers()
        {
            ushort[] mods = new ushort[]
            {
                VK_LCONTROL, VK_RCONTROL, VK_CONTROL,
                VK_LMENU, VK_RMENU, VK_MENU,
                VK_LSHIFT, VK_RSHIFT, VK_SHIFT
            };
            for (int i = 0; i < mods.Length; i++)
            {
                if ((GetAsyncKeyState(mods[i]) & 0x8000) != 0)
                {
                    SendOneKey(mods[i], true);
                }
            }
        }

        private static POINT MoveCursorPhysical(int x, int y)
        {
            POINT pt = new POINT { X = x, Y = y };
            for (int attempt = 0; attempt < 3; attempt++)
            {
                SetCursorPos(x, y);
                Thread.Sleep(12);
                if (GetCursorPos(out pt) && Math.Abs(pt.X - x) <= 3 && Math.Abs(pt.Y - y) <= 3)
                {
                    return pt;
                }

                // Fallback: normalized SendInput absolute move across full physical virtual desktop.
                int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
                int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

                int normX = (int)Math.Round(((double)(x - vx) * 65535.0) / Math.Max(1, vw - 1));
                int normY = (int)Math.Round(((double)(y - vy) * 65535.0) / Math.Max(1, vh - 1));
                normX = Math.Max(0, Math.Min(65535, normX));
                normY = Math.Max(0, Math.Min(65535, normY));

                INPUT[] move = new INPUT[1];
                move[0].type = INPUT_MOUSE;
                move[0].U.mi.dx = normX;
                move[0].U.mi.dy = normY;
                move[0].U.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
                SendInput(1, move, Marshal.SizeOf(typeof(INPUT)));
                Thread.Sleep(12);
                if (GetCursorPos(out pt) && Math.Abs(pt.X - x) <= 3 && Math.Abs(pt.Y - y) <= 3)
                {
                    return pt;
                }
            }

            if (!GetCursorPos(out pt))
            {
                pt = new POINT { X = x, Y = y };
            }
            return pt;
        }

        public static int[] ClickAt(int x, int y, bool withCtrl, bool withShift)
        {
            ReleaseAllModifiers();

            // Hold modifiers BEFORE positioning the cursor so no modifier sleep creates a drift window
            // between final SetCursorPos(x, y) and MOUSEEVENTF_LEFTDOWN.
            if (withCtrl)
            {
                SendOneKey(VK_LCONTROL, false);
                Thread.Sleep(45);
            }
            if (withShift)
            {
                SendOneKey(VK_LSHIFT, false);
                Thread.Sleep(45);
            }

            POINT landed = MoveCursorPhysical(x, y);

            // Re-pin cursor immediately before LEFTDOWN (zero sleep gap) to eliminate physical mouse/RDP jitter.
            SetCursorPos(x, y);
            if (!GetCursorPos(out landed))
            {
                landed = new POINT { X = x, Y = y };
            }

            INPUT[] down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].U.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
            SendInput(1, down, Marshal.SizeOf(typeof(INPUT)));
            Thread.Sleep(40);

            SetCursorPos(x, y);
            INPUT[] up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].U.mi.dwFlags = MOUSEEVENTF_LEFTUP;
            SendInput(1, up, Marshal.SizeOf(typeof(INPUT)));
            Thread.Sleep(35);

            if (withShift)
            {
                SendOneKey(VK_LSHIFT, true);
                Thread.Sleep(25);
            }
            if (withCtrl)
            {
                SendOneKey(VK_LCONTROL, true);
                Thread.Sleep(30);
            }

            return new int[] { landed.X, landed.Y };
        }

        public static void SendKeyCombo(ushort[] modifiers, ushort vk)
        {
            ReleaseAllModifiers();
            if (modifiers != null)
            {
                for (int i = 0; i < modifiers.Length; i++)
                {
                    SendOneKey(modifiers[i], false);
                    Thread.Sleep(30);
                }
            }

            SendOneKey(vk, false);
            Thread.Sleep(35);
            SendOneKey(vk, true);
            Thread.Sleep(30);

            if (modifiers != null)
            {
                for (int i = modifiers.Length - 1; i >= 0; i--)
                {
                    SendOneKey(modifiers[i], true);
                    Thread.Sleep(25);
                }
            }
        }

        public static void SendAsciiKeystrokes(string text, int perKeyDelayMs)
        {
            if (string.IsNullOrEmpty(text)) return;
            ReleaseAllModifiers();

            IntPtr fg = GetForegroundWindow();
            uint dummyPid;
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out dummyPid) : 0;
            IntPtr hkl = fgTid != 0 ? GetKeyboardLayout(fgTid) : GetKeyboardLayout(0);

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                short vkScan = hkl != IntPtr.Zero ? VkKeyScanExW(ch, hkl) : VkKeyScanW(ch);
                if (vkScan == -1)
                {
                    vkScan = VkKeyScanW(ch);
                }
                if (vkScan == -1)
                {
                    throw new InvalidOperationException("Cannot map character '" + ch + "' to virtual key on active keyboard layout.");
                }

                ushort vk = (ushort)(vkScan & 0xFF);
                int shiftState = (vkScan >> 8) & 0xFF;
                bool needShift = (shiftState & 1) != 0;
                bool needCtrl = (shiftState & 2) != 0;
                bool needAlt = (shiftState & 4) != 0;

                if (needCtrl) { SendOneKey(VK_LCONTROL, false); Thread.Sleep(20); }
                if (needAlt) { SendOneKey(VK_LMENU, false); Thread.Sleep(20); }
                if (needShift) { SendOneKey(VK_LSHIFT, false); Thread.Sleep(20); }

                SendOneKey(vk, false);
                Thread.Sleep(20);
                SendOneKey(vk, true);

                if (needShift) { Thread.Sleep(20); SendOneKey(VK_LSHIFT, true); }
                if (needAlt) { Thread.Sleep(20); SendOneKey(VK_LMENU, true); }
                if (needCtrl) { Thread.Sleep(20); SendOneKey(VK_LCONTROL, true); }

                if (perKeyDelayMs > 0)
                {
                    Thread.Sleep(perKeyDelayMs);
                }
            }
        }

        public static bool SetClipboardText(string text)
        {
            string value = text ?? string.Empty;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        EmptyClipboard();
                        int bytes = (value.Length + 1) * 2;
                        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                        if (hGlobal == IntPtr.Zero) return false;

                        IntPtr locked = GlobalLock(hGlobal);
                        if (locked == IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                            return false;
                        }

                        try
                        {
                            Marshal.Copy(value.ToCharArray(), 0, locked, value.Length);
                            Marshal.WriteInt16(locked, value.Length * 2, 0);
                        }
                        finally
                        {
                            GlobalUnlock(hGlobal);
                        }

                        if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                            return false;
                        }

                        return true;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(25);
            }
            return false;
        }

        public static string GetClipboardText()
        {
            for (int attempt = 0; attempt < 25; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    try
                    {
                        if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                        {
                            return null;
                        }
                        IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                        if (hData == IntPtr.Zero) return null;
                        IntPtr locked = GlobalLock(hData);
                        if (locked == IntPtr.Zero) return null;
                        try
                        {
                            return Marshal.PtrToStringUni(locked);
                        }
                        finally
                        {
                            GlobalUnlock(hData);
                        }
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(25);
            }
            return null;
        }

        public static int[] GetWindowBounds(IntPtr hwnd, bool useDwmExtendedBounds)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;

            RECT rect = new RECT();
            bool gotRect = false;
            if (useDwmExtendedBounds)
            {
                gotRect = (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(RECT))) == 0);
            }

            if (!gotRect)
            {
                if (!GetWindowRect(hwnd, out rect)) return null;
            }

            return new int[] { rect.Left, rect.Top, rect.Right, rect.Bottom };
        }
    }
}
"@
}

$script:DpiDiag = [PressInsertE2E.NativeDriver]::EnablePerMonitorDpiV2()

# Load UIA, WinForms, and Drawing assemblies AFTER PerMonitorV2 DPI awareness is active so
# UIA BoundingRectangle and Win32 mouse/window coordinates share the exact physical pixel space.
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# ---------------------------------------------------------------------------
# Logging, assertions & helper functions
# ---------------------------------------------------------------------------

$script:StepResults = New-Object System.Collections.ArrayList
$script:CapturedScreenshots = New-Object System.Collections.ArrayList
$script:RunStartTime = Get-Date

function Write-Info {
    param([string]$Message)
    $ts = (Get-Date).ToString("HH:mm:ss.fff")
    Write-Host "[$ts] [E2E] $Message"
}

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )
    if (-not $Condition) {
        throw "ASSERTION FAILED: $Message"
    }
}

function Format-RedactedSummary {
    param([string]$Value)
    if ($null -eq $Value) {
        return "<null>"
    }
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Value)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha.ComputeHash($bytes)
        $hex = ([System.BitConverter]::ToString($hashBytes) -replace "-", "").ToLowerInvariant().Substring(0, 12)
        return "len=$($Value.Length), sha256=$hex"
    } finally {
        $sha.Dispose()
    }
}

function Assert-EqualExact {
    param(
        [string]$Actual,
        [string]$Expected,
        [string]$Context
    )
    if ($Actual -cne $Expected) {
        $expSummary = Format-RedactedSummary -Value $Expected
        $actSummary = Format-RedactedSummary -Value $Actual
        throw "ASSERTION FAILED ($Context): expected=[$expSummary] actual=[$actSummary]"
    }
}

function Invoke-Step {
    param(
        [string]$Name,
        [scriptblock]$Body
    )
    Write-Info ">>> START $Name"
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Body
    $sw.Stop()
    $elapsed = [Math]::Round($sw.Elapsed.TotalSeconds, 2)
    [void]$script:StepResults.Add([PSCustomObject]@{
        Step    = $Name
        Status  = "PASS"
        Seconds = $elapsed
    })
    Write-Info "<<< PASS  $Name (${elapsed}s)"
}

function Write-Utf8NoBom {
    param(
        [string]$Path,
        [string]$Content
    )
    $dir = Split-Path -Parent $Path
    if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    $tmp = "$Path.tmp-$([Guid]::NewGuid().ToString('N'))"
    [System.IO.File]::WriteAllText($tmp, $Content, (New-Object System.Text.UTF8Encoding($false)))
    if (Test-Path $Path) {
        Remove-Item -Path $Path -Force -ErrorAction SilentlyContinue
    }
    Move-Item -Path $tmp -Destination $Path -Force
}

function New-SamplePngFile {
    param([string]$Path)
    $bmp = New-Object System.Drawing.Bitmap(128, 128)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.Clear([System.Drawing.Color]::FromArgb(255, 250, 249, 245))
        $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 215, 108, 66))
        $g.FillEllipse($brush, 18, 18, 92, 92)
        $brush.Dispose()
        $inner = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 255, 255, 255))
        $font = New-Object System.Drawing.Font("Segoe UI", 24, [System.Drawing.FontStyle]::Bold)
        $g.DrawString("PI", $font, $inner, 42, 42)
        $font.Dispose()
        $inner.Dispose()
        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $g.Dispose()
        $bmp.Dispose()
    }
}

# ---------------------------------------------------------------------------
# UI Automation helpers
# ---------------------------------------------------------------------------

function Find-UiaWindow {
    param(
        [int]$ProcessId,
        [string]$AutomationId,
        [System.Windows.Automation.AutomationElement]$OwnerWindow = $null,
        [int]$TimeoutMs = 15000
    )
    $pidCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $aidCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    $cond = New-Object System.Windows.Automation.AndCondition($pidCond, $aidCond)

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        # Check owned modal children under OwnerWindow first (avoids scanning unrelated desktop top-level windows).
        if ($null -ne $OwnerWindow) {
            try {
                $owned = $OwnerWindow.FindFirst([System.Windows.Automation.TreeScope]::Children, $aidCond)
                if ($null -ne $owned) {
                    return $owned
                }
            } catch {
                # Owner element may be temporarily busy while modal opens.
            }
        }

        # Filter RootElement children by ProcessId first so slow third-party apps are never queried via UIA IPC.
        $procWindows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children, $pidCond)
        for ($i = 0; $i -lt $procWindows.Count; $i++) {
            try {
                $w = $procWindows.Item($i)
                if ($w.Current.AutomationId -eq $AutomationId) {
                    return $w
                }
            } catch {}
        }

        Start-Sleep -Milliseconds 80
    }
    throw "Timed out after ${TimeoutMs}ms waiting for UIA window AutomationId='$AutomationId' (PID=$ProcessId)."
}

function Wait-UiaWindowClosed {
    param(
        [int]$ProcessId,
        [string]$AutomationId,
        [System.Windows.Automation.AutomationElement]$OwnerWindow = $null,
        [int]$TimeoutMs = 8000
    )
    $pidCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    $aidCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $stillOpen = $false
        if ($null -ne $OwnerWindow) {
            try {
                if ($null -ne $OwnerWindow.FindFirst([System.Windows.Automation.TreeScope]::Children, $aidCond)) {
                    $stillOpen = $true
                }
            } catch {}
        }
        if (-not $stillOpen) {
            $procWindows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
                [System.Windows.Automation.TreeScope]::Children, $pidCond)
            for ($i = 0; $i -lt $procWindows.Count; $i++) {
                try {
                    if ($procWindows.Item($i).Current.AutomationId -eq $AutomationId) {
                        $stillOpen = $true
                        break
                    }
                } catch {}
            }
        }
        if (-not $stillOpen) {
            return
        }
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out after ${TimeoutMs}ms waiting for UIA window '$AutomationId' to close."
}

function Find-UiaDescendant {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [string]$AutomationId,
        [int]$TimeoutMs = 8000
    )
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        try {
            $found = $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
            if ($null -ne $found) {
                return $found
            }
        } catch {
            # Ignore transient UIA tree refresh exceptions.
        }
        Start-Sleep -Milliseconds 80
    }
    throw "Timed out after ${TimeoutMs}ms waiting for UIA descendant AutomationId='$AutomationId'."
}

function Invoke-UiaElement {
    param(
        [System.Windows.Automation.AutomationElement]$Element,
        [switch]$AsyncModal
    )
    $patternObj = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$patternObj)) {
        $inv = [System.Windows.Automation.InvokePattern]$patternObj
        if ($AsyncModal.IsPresent) {
            # WPF Button.Click handlers that synchronously call Window.ShowDialog() block UIA Invoke()
            # until the modal closes (or UIA's ~15s IPC timeout). Dispatch on a pure C# background thread
            # so the runner can immediately locate and drive the modal dialog.
            [PressInsertE2E.NativeDriver]::InvokePatternAsync($inv)
            return
        }
        $inv.Invoke()
        return
    }
    $rect = $Element.Current.BoundingRectangle
    if ($rect.Width -le 0 -or $rect.Height -le 0) {
        throw "Element '$($Element.Current.AutomationId)' has no InvokePattern and invalid BoundingRectangle."
    }
    $cx = [int][Math]::Round($rect.Left + $rect.Width / 2.0)
    $cy = [int][Math]::Round($rect.Top + $rect.Height / 2.0)
    [PressInsertE2E.NativeDriver]::ClickAt($cx, $cy, $false, $false) | Out-Null
}

function Select-UiaRadio {
    param([System.Windows.Automation.AutomationElement]$Element)
    $patternObj = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$patternObj)) {
        ([System.Windows.Automation.SelectionItemPattern]$patternObj).Select()
        return
    }
    Invoke-UiaElement -Element $Element
}

function Set-UiaText {
    param(
        [System.Windows.Automation.AutomationElement]$Element,
        [string]$Value
    )
    $patternObj = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$patternObj)) {
        ([System.Windows.Automation.ValuePattern]$patternObj).SetValue($Value)
        return
    }
    throw "Element '$($Element.Current.AutomationId)' does not support ValuePattern."
}

function Scroll-UiaElementIntoView {
    param([System.Windows.Automation.AutomationElement]$Element)
    $scrollObj = $null
    if ($Element.TryGetCurrentPattern([System.Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scrollObj)) {
        try {
            ([System.Windows.Automation.ScrollItemPattern]$scrollObj).ScrollIntoView()
            Start-Sleep -Milliseconds 100
        } catch {
            # Ignore if container does not need scrolling.
        }
    }
}

function Click-UiaCard {
    param(
        [System.Windows.Automation.AutomationElement]$CardElement,
        [System.Windows.Automation.AutomationElement]$ScrollContainer = $null,
        [System.Windows.Automation.AutomationElement]$MainWindow = $null,
        [switch]$WithCtrl
    )
    Scroll-UiaElementIntoView -Element $CardElement

    $rect = $CardElement.Current.BoundingRectangle
    $aid = $CardElement.Current.AutomationId
    if ($rect.Width -le 0 -or $rect.Height -le 0 -or [double]::IsInfinity($rect.Left) -or [double]::IsInfinity($rect.Top)) {
        throw "Card '$aid' has invalid BoundingRectangle ($rect)."
    }
    if ($CardElement.Current.IsOffscreen) {
        throw "Card '$aid' is still offscreen after ScrollIntoView() (rect=$rect)."
    }

    # Aim at lower-middle body of card to avoid top badge/button header strip (EditAliasButton/AddAliasButton/Insert/Icons).
    $cx = [int][Math]::Round($rect.Left + $rect.Width * 0.45)
    $cy = [int][Math]::Round($rect.Top + $rect.Height * 0.65)

    if ($null -ne $ScrollContainer) {
        $cRect = $ScrollContainer.Current.BoundingRectangle
        if ($cRect.Width -gt 0 -and $cRect.Height -gt 0) {
            $visTop = [Math]::Max($rect.Top + 6.0, $cRect.Top + 6.0)
            $visBottom = [Math]::Min($rect.Bottom - 6.0, $cRect.Bottom - 6.0)

            # Avoid clicking through the floating SelectionCommandDock when it is visible near the bottom.
            if ($null -ne $MainWindow) {
                try {
                    $dockCond = New-Object System.Windows.Automation.PropertyCondition(
                        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "SelectionCommandDock")
                    $dockEl = $MainWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $dockCond)
                    if ($null -ne $dockEl -and -not $dockEl.Current.IsOffscreen) {
                        $dockRect = $dockEl.Current.BoundingRectangle
                        if ($dockRect.Height -gt 0 -and $dockRect.Top -lt $visBottom) {
                            $visBottom = [Math]::Min($visBottom, $dockRect.Top - 6.0)
                        }
                    }
                } catch {}
            }

            if ($visBottom -le $visTop) {
                throw "Card '$aid' (rect=$rect) is outside unoccluded ScrollContainer viewport (rect=$cRect)."
            }
            if ($cy -lt $visTop -or $cy -gt $visBottom) {
                $cy = [int][Math]::Round(($visTop + $visBottom) / 2.0)
            }
        }
    }

    $pos = $null
    for ($clickAttempt = 1; $clickAttempt -le 2; $clickAttempt++) {
        $pos = [PressInsertE2E.NativeDriver]::ClickAt($cx, $cy, $WithCtrl.IsPresent, $false)
        $dx = [Math]::Abs([int]$pos[0] - $cx)
        $dy = [Math]::Abs([int]$pos[1] - $cy)
        Write-Info ("  Clicked {0} (WithCtrl={1}, attempt={2}) rect=({3},{4},{5}x{6}) target=({7},{8}) cursor=({9},{10})" -f `
            $aid, $WithCtrl.IsPresent, $clickAttempt, [int][Math]::Round($rect.Left), [int][Math]::Round($rect.Top), `
            [int][Math]::Round($rect.Width), [int][Math]::Round($rect.Height), $cx, $cy, $pos[0], $pos[1])
        if ($dx -le 4 -and $dy -le 4) {
            break
        }
        Write-Info "  WARNING: cursor drifted by (${dx}px, ${dy}px) before click; retrying pin & click..."
        Start-Sleep -Milliseconds 60
    }
}

function Click-UiaCenter {
    param([System.Windows.Automation.AutomationElement]$Element)
    Scroll-UiaElementIntoView -Element $Element
    $rect = $Element.Current.BoundingRectangle
    $aid = $Element.Current.AutomationId
    if ($rect.Width -le 0 -or $rect.Height -le 0 -or [double]::IsInfinity($rect.Left) -or [double]::IsInfinity($rect.Top)) {
        throw "Element '$aid' has invalid BoundingRectangle ($rect)."
    }
    $cx = [int][Math]::Round($rect.Left + $rect.Width * 0.5)
    $cy = [int][Math]::Round($rect.Top + $rect.Height * 0.5)
    for ($clickAttempt = 1; $clickAttempt -le 2; $clickAttempt++) {
        $pos = [PressInsertE2E.NativeDriver]::ClickAt($cx, $cy, $false, $false)
        $dx = [Math]::Abs([int]$pos[0] - $cx)
        $dy = [Math]::Abs([int]$pos[1] - $cy)
        Write-Info ("  Clicked element '{0}' (attempt={1}) rect=({2},{3},{4}x{5}) target=({6},{7}) cursor=({8},{9})" -f `
            $aid, $clickAttempt, [int][Math]::Round($rect.Left), [int][Math]::Round($rect.Top), `
            [int][Math]::Round($rect.Width), [int][Math]::Round($rect.Height), $cx, $cy, $pos[0], $pos[1])
        if ($dx -le 4 -and $dy -le 4) {
            break
        }
        Write-Info "  WARNING: cursor drifted by (${dx}px, ${dy}px) before click; retrying pin & click..."
        Start-Sleep -Milliseconds 60
    }
}

function Get-UiaCardItemStatus {
    param([System.Windows.Automation.AutomationElement]$CardElement)
    try {
        $status = [string]$CardElement.Current.ItemStatus
        if ($null -eq $status) { return "" }
        return $status.Trim()
    } catch {
        return "<err>"
    }
}

function Wait-UiaCardSelectionStatuses {
    param(
        [System.Windows.Automation.AutomationElement]$MainWindow,
        [IntPtr]$MainHwnd,
        [hashtable]$ExpectedStatuses,
        [string]$Context,
        [int]$TimeoutMs = 2500
    )
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $lastReport = @()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $allMatch = $true
        $report = @()
        foreach ($rid in ($ExpectedStatuses.Keys | Sort-Object)) {
            $el = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$rid" -TimeoutMs 1500
            $actual = Get-UiaCardItemStatus -CardElement $el
            $exp = [string]$ExpectedStatuses[$rid]
            $r = $el.Current.BoundingRectangle
            $report += ("Card_{0}: status='{1}'(expected='{2}') offscreen={3} rect=({4},{5},{6}x{7})" -f `
                $rid, $actual, $exp, $el.Current.IsOffscreen, `
                [int][Math]::Round($r.Left), [int][Math]::Round($r.Top), [int][Math]::Round($r.Width), [int][Math]::Round($r.Height))
            if ($actual -cne $exp) {
                $allMatch = $false
            }
        }
        $lastReport = $report
        if ($allMatch) {
            return
        }
        Start-Sleep -Milliseconds 80
    }
    $mwRect = $MainWindow.Current.BoundingRectangle
    $mwDpi = [PressInsertE2E.NativeDriver]::GetWindowDpiInfo($MainHwnd)
    throw ("UIA card selection verification FAILED ($Context). RunnerDpi=[$script:DpiDiag] MainWindow=[$mwDpi rect=$mwRect] Cards=[ " + ($lastReport -join " | ") + " ]")
}

# ---------------------------------------------------------------------------
# Target host & clipboard helpers
# ---------------------------------------------------------------------------

function Start-InsertionTarget {
    param(
        [string]$FixturePath,
        [string]$Title,
        [switch]$RejectFiles,
        [string]$StateFile,
        [string]$ControlFile,
        [int]$PosX,
        [int]$PosY
    )
    $rejectFlag = ""
    if ($RejectFiles.IsPresent) {
        $rejectFlag = " -RejectFiles"
    }
    # Pass a single properly quoted argument string so Windows PowerShell 5.1 preserves spaces in titles/paths.
    $argString = "-STA -NoProfile -ExecutionPolicy Bypass -File `"$FixturePath`" -WindowTitle `"$Title`"$rejectFlag -StateFile `"$StateFile`" -ControlFile `"$ControlFile`" -PositionX $PosX -PositionY $PosY -Width 640 -Height 360"
    $proc = Start-Process -FilePath "powershell.exe" -ArgumentList $argString -PassThru -WindowStyle Normal

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 15000) {
        if ($proc.HasExited) {
            throw "Target '$Title' exited unexpectedly with code $($proc.ExitCode)."
        }
        if (Test-Path $StateFile) {
            try {
                $raw = [System.IO.File]::ReadAllText($StateFile)
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    $state = $raw | ConvertFrom-Json
                    if ($state.hwndInt -gt 0) {
                        return [PSCustomObject]@{
                            Process     = $proc
                            Title       = $Title
                            StateFile   = $StateFile
                            ControlFile = $ControlFile
                            Hwnd        = [IntPtr]([int64]$state.hwndInt)
                            HwndHex     = [string]$state.hwnd
                            HwndInt     = [int64]$state.hwndInt
                            Pid         = [int]$state.pid
                        }
                    }
                }
            } catch {
                # State file may still be moving into place.
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for Target '$Title' state file '$StateFile'."
}

function Send-TargetCommand {
    param(
        [PSCustomObject]$Target,
        [string]$Command
    )
    Write-Utf8NoBom -Path $Target.ControlFile -Content $Command
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 2500) {
        if (-not (Test-Path $Target.ControlFile)) {
            Start-Sleep -Milliseconds 60
            return
        }
        Start-Sleep -Milliseconds 40
    }
    throw "Target '$($Target.Title)' did not consume control command '$Command' within 2500ms."
}

function Get-TargetSnapshot {
    param(
        [PSCustomObject]$Target,
        [string]$TempDir
    )
    $snapFile = Join-Path $TempDir ("snap-" + [Guid]::NewGuid().ToString("N") + ".json")
    try {
        Send-TargetCommand -Target $Target -Command "snapshot:$snapFile"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        while ($sw.ElapsedMilliseconds -lt 3000) {
            if (Test-Path $snapFile) {
                $raw = [System.IO.File]::ReadAllText($snapFile)
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    return ($raw | ConvertFrom-Json)
                }
            }
            Start-Sleep -Milliseconds 40
        }
        throw "Timed out waiting for snapshot from target '$($Target.Title)'."
    } finally {
        if (Test-Path $snapFile) {
            Remove-Item -Path $snapFile -Force -ErrorAction SilentlyContinue
        }
    }
}

function Wait-TargetSnapshotMatch {
    param(
        [PSCustomObject]$Target,
        [string]$TempDir,
        [scriptblock]$Predicate,
        [string]$Description,
        [int]$TimeoutMs = 6000
    )
    $lastSnap = $null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $lastSnap = Get-TargetSnapshot -Target $Target -TempDir $TempDir
        if (& $Predicate $lastSnap) {
            return $lastSnap
        }
        Start-Sleep -Milliseconds 120
    }
    $lastTextSummary = if ($null -ne $lastSnap) { Format-RedactedSummary -Value ([string]$lastSnap.text) } else { "<null>" }
    $lastTitle = if ($null -ne $lastSnap) { $lastSnap.title } else { "<null>" }
    $lastRej = if ($null -ne $lastSnap) { $lastSnap.fileRejectedCount } else { -1 }
    $fgNow = [PressInsertE2E.NativeDriver]::GetForegroundWindow()
    $fgNowTitle = [PressInsertE2E.NativeDriver]::GetWindowTitle($fgNow)
    throw "Timed out after ${TimeoutMs}ms waiting for '$Description' on '$($Target.Title)'. Last observed: title=[$lastTitle] text=[$lastTextSummary] fileRejectedCount=$lastRej fgNow=[$fgNow '$fgNowTitle']"
}

function Set-ActiveTargetOverride {
    param(
        [PSCustomObject]$Target,
        [string]$ActiveStateFile
    )
    $payload = @{
        hwnd        = $Target.HwndHex
        hwndInt     = $Target.HwndInt
        pid         = $Target.Pid
        title       = $Target.Title
    } | ConvertTo-Json -Compress
    Write-Utf8NoBom -Path $ActiveStateFile -Content $payload
}

function Focus-TargetWindow {
    param([PSCustomObject]$Target)
    Send-TargetCommand -Target $Target -Command "activate"
    [PressInsertE2E.NativeDriver]::ForceForeground($Target.Hwnd) | Out-Null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 3000) {
        if ([PressInsertE2E.NativeDriver]::GetForegroundWindow() -eq $Target.Hwnd) {
            Start-Sleep -Milliseconds 120
            return
        }
        [PressInsertE2E.NativeDriver]::ForceForeground($Target.Hwnd) | Out-Null
        Start-Sleep -Milliseconds 80
    }
    throw "Failed to focus target window '$($Target.Title)' (HWND=$($Target.HwndHex)). Current FG=$([PressInsertE2E.NativeDriver]::GetForegroundWindow())"
}

function Focus-MainWindow {
    param([IntPtr]$MainHwnd)
    [PressInsertE2E.NativeDriver]::ForceForeground($MainHwnd) | Out-Null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 3000) {
        if ([PressInsertE2E.NativeDriver]::GetForegroundWindow() -eq $MainHwnd) {
            Start-Sleep -Milliseconds 120
            return
        }
        [PressInsertE2E.NativeDriver]::ForceForeground($MainHwnd) | Out-Null
        Start-Sleep -Milliseconds 80
    }
    $fg = [PressInsertE2E.NativeDriver]::GetForegroundWindow()
    $fgTitle = [PressInsertE2E.NativeDriver]::GetWindowTitle($fg)
    throw "Failed to focus MainWindow (HWND=$MainHwnd). Current FG=$fg ('$fgTitle')"
}

function Set-ClipboardSentinel {
    param([string]$Sentinel)
    if (-not $script:ClipboardTouched) {
        $script:OriginalUserClipboard = [PressInsertE2E.NativeDriver]::GetClipboardText()
        $script:ClipboardTouched = $true
    }
    $ok = [PressInsertE2E.NativeDriver]::SetClipboardText($Sentinel)
    Assert-True $ok ("SetClipboardText failed (" + (Format-RedactedSummary -Value $Sentinel) + ")")
    $readBack = [PressInsertE2E.NativeDriver]::GetClipboardText()
    Assert-EqualExact -Actual $readBack -Expected $Sentinel -Context "Verify clipboard sentinel set"
}

function Wait-ClipboardRestored {
    param(
        [string]$Expected,
        [string]$Context,
        [int]$TimeoutMs = 4500
    )
    $last = $null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        $last = [PressInsertE2E.NativeDriver]::GetClipboardText()
        if ($last -ceq $Expected) {
            return
        }
        Start-Sleep -Milliseconds 80
    }
    $expSummary = Format-RedactedSummary -Value $Expected
    $actSummary = Format-RedactedSummary -Value $last
    throw "Clipboard was NOT restored ($Context): expected=[$expSummary] actual=[$actSummary]"
}

function Wait-ForegroundHwnd {
    param(
        [IntPtr]$ExpectedHwnd,
        [string]$Context,
        [int]$TimeoutMs = 3000
    )
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if ([PressInsertE2E.NativeDriver]::GetForegroundWindow() -eq $ExpectedHwnd) {
            return
        }
        Start-Sleep -Milliseconds 60
    }
    $actual = [PressInsertE2E.NativeDriver]::GetForegroundWindow()
    $actualTitle = [PressInsertE2E.NativeDriver]::GetWindowTitle($actual)
    throw "Foreground window mismatch ($Context): expected HWND=$ExpectedHwnd, actual HWND=$actual ('$actualTitle')"
}

function Start-PressInsertProcess {
    param(
        [string]$StageExePath,
        [string]$DataDir,
        [string]$TargetStateFile
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $StageExePath
    $psi.WorkingDirectory = Split-Path -Parent $StageExePath
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables["PRESSINSERT_DATA_DIR"] = $DataDir
    $psi.EnvironmentVariables["PRESSINSERT_DESKTOP_E2E"] = "1"
    $psi.EnvironmentVariables["PRESSINSERT_E2E_ENABLE_DIRECT_INSERT"] = "1"
    $psi.EnvironmentVariables["PI_ALLOW_INJECTED_DIRECT_INSERT"] = "1"
    $psi.EnvironmentVariables["PRESSINSERT_E2E_TARGET_STATE_FILE"] = $TargetStateFile

    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to launch PressInsert from '$StageExePath'."
    }
    return $proc
}

function Save-OptionalScreenshot {
    param(
        [string]$Dir,
        [string]$FileName,
        [IntPtr]$WindowHwnd,
        [bool]$UseDwmBounds = $true
    )
    if ([string]::IsNullOrWhiteSpace($Dir)) {
        return
    }
    if (-not (Test-Path $Dir)) {
        New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    }
    Start-Sleep -Milliseconds 350
    $outPath = Join-Path $Dir $FileName

    # On an active DWM-composited interactive desktop, CopyFromScreen captures full DirectX WPF content
    # (Fluent Mica, dark titlebar, rounded corners, and transparent DropShadowEffect overlays) accurately.
    if ($script:IsInteractiveDesktop) {
        $dwmBounds = [PressInsertE2E.NativeDriver]::GetWindowBounds($WindowHwnd, $UseDwmBounds)
        Assert-True ($null -ne $dwmBounds) "Failed to read window bounds for screenshot '$outPath' (HWND=$WindowHwnd)"
        $vsBounds = [PressInsertE2E.NativeDriver]::GetVirtualScreenBounds()
        $vsLeft = [int]$vsBounds[0]
        $vsTop = [int]$vsBounds[1]
        $vsRight = $vsLeft + [int]$vsBounds[2]
        $vsBottom = $vsTop + [int]$vsBounds[3]
        $left = [Math]::Max($vsLeft, [int]$dwmBounds[0])
        $top = [Math]::Max($vsTop, [int]$dwmBounds[1])
        $right = [Math]::Min($vsRight, [int]$dwmBounds[2])
        $bottom = [Math]::Min($vsBottom, [int]$dwmBounds[3])
        $cw = $right - $left
        $ch = $bottom - $top
        Assert-True ($cw -gt 0 -and $ch -gt 0) "Invalid screenshot dimensions (${cw}x${ch}) for '$outPath'"

        $bmp = New-Object System.Drawing.Bitmap($cw, $ch, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.CopyFromScreen($left, $top, 0, 0, (New-Object System.Drawing.Size($cw, $ch)), [System.Drawing.CopyPixelOperation]::SourceCopy)
            $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $g.Dispose()
            $bmp.Dispose()
        }
    } else {
        # Non-input desktops do not run DWM composition for DirectX WPF surfaces; PrintWindow is best-effort only.
        $bounds = [PressInsertE2E.NativeDriver]::GetWindowBounds($WindowHwnd, $false)
        Assert-True ($null -ne $bounds) "Failed to read window bounds for screenshot '$outPath' (HWND=$WindowHwnd)"
        $width = [int]$bounds[2] - [int]$bounds[0]
        $height = [int]$bounds[3] - [int]$bounds[1]
        Assert-True ($width -gt 0 -and $height -gt 0) "Invalid screenshot dimensions (${width}x${height}) for '$outPath'"

        $bmp = New-Object System.Drawing.Bitmap($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $hdc = $g.GetHdc()
            try {
                [PressInsertE2E.NativeDriver]::PrintWindow($WindowHwnd, $hdc, 2) | Out-Null
            } finally {
                $g.ReleaseHdc($hdc)
            }
            $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $g.Dispose()
            $bmp.Dispose()
        }
    }

    $fi = Get-Item $outPath
    Assert-True ($fi.Length -gt 4096) "Screenshot '$outPath' looks empty/corrupt ($($fi.Length) bytes)"
    [void]$script:CapturedScreenshots.Add($outPath)
    Write-Info "Captured screenshot: $outPath ($($fi.Length) bytes)"
}

function Create-ContentViaUia {
    param(
        [int]$AppPid,
        [System.Windows.Automation.AutomationElement]$MainWindow,
        [ValidateSet("Text", "Url", "File")][string]$Type,
        [string]$Payload,
        [string]$Alias,
        [string]$Note,
        [string]$Tags,
        [int]$ExpectedRapidId
    )
    $createBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "CreateContentButton"
    Invoke-UiaElement -Element $createBtn -AsyncModal
    Start-Sleep -Milliseconds 150

    $dlg = Find-UiaWindow -ProcessId $AppPid -AutomationId "ContentEditorDialog" -OwnerWindow $MainWindow -TimeoutMs 8000
    Start-Sleep -Milliseconds 120

    if ($Type -eq "Text") {
        Select-UiaRadio -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentTypeTextRadio")
        Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentTextInput") -Value $Payload
    } elseif ($Type -eq "Url") {
        Select-UiaRadio -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentTypeUrlRadio")
        Start-Sleep -Milliseconds 100
        Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentUrlInput") -Value $Payload
    } else {
        Select-UiaRadio -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentTypeFileRadio")
        Start-Sleep -Milliseconds 100
        Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "FilePathInput") -Value $Payload
    }

    Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "RapidAliasInput") -Value $Alias
    if (-not [string]::IsNullOrWhiteSpace($Note)) {
        Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentNoteInput") -Value $Note
    }
    if (-not [string]::IsNullOrWhiteSpace($Tags)) {
        Set-UiaText -Element (Find-UiaDescendant -Root $dlg -AutomationId "ContentTagsInput") -Value $Tags
    }

    Invoke-UiaElement -Element (Find-UiaDescendant -Root $dlg -AutomationId "SaveContentButton")
    Wait-UiaWindowClosed -ProcessId $AppPid -AutomationId "ContentEditorDialog" -OwnerWindow $MainWindow -TimeoutMs 8000

    $card = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$ExpectedRapidId" -TimeoutMs 8000
    Assert-True ($null -ne $card) "ContentCard_$ExpectedRapidId not found after creating $Type item '$Alias'"
    return $card
}

function Get-QuickInsertDiagnostics {
    param([System.Windows.Automation.AutomationElement]$MainWindow)
    $exprVal = "<none>"
    $errVal = "<none>"
    try {
        $exprCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "InputIndicatorExpression")
        $exprEl = $MainWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $exprCond)
        if ($null -ne $exprEl) {
            $raw = [string]$exprEl.Current.Name
            if ($raw.Length -gt 64) { $raw = $raw.Substring(0, 64) + "..." }
            $exprVal = $raw
        }
    } catch {}
    try {
        $errCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "InputIndicatorError")
        $errEl = $MainWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $errCond)
        if ($null -ne $errEl) {
            $rawErr = [string]$errEl.Current.Name
            if ($rawErr.Length -gt 96) { $rawErr = $rawErr.Substring(0, 96) + "..." }
            $errVal = $rawErr
        }
    } catch {}
    $fg = [PressInsertE2E.NativeDriver]::GetForegroundWindow()
    $fgTitle = [PressInsertE2E.NativeDriver]::GetWindowTitle($fg)
    $hkl = [PressInsertE2E.NativeDriver]::GetForegroundKeyboardLayoutHex()
    return "expr=[$exprVal] advisoryErr=[$errVal] fg=[$fg '$fgTitle'] hkl=[$hkl]"
}

function Invoke-QuickInsertInMainWindow {
    param(
        [IntPtr]$MainHwnd,
        [System.Windows.Automation.AutomationElement]$MainWindow,
        [string]$Expression,
        [switch]$PressEnter,
        [int]$PerKeyDelayMs = 35
    )
    Focus-MainWindow -MainHwnd $MainHwnd
    # Clear any active overlay / search box / combo box focus cleanly.
    [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_ESCAPE)
    Start-Sleep -Milliseconds 90
    [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_ESCAPE)
    Start-Sleep -Milliseconds 120
    Wait-ForegroundHwnd -ExpectedHwnd $MainHwnd -Context "Invoke-QuickInsertInMainWindow pre-type focus" -TimeoutMs 2500

    [PressInsertE2E.NativeDriver]::SendAsciiKeystrokes($Expression, $PerKeyDelayMs)
    Start-Sleep -Milliseconds 200

    if ($PressEnter.IsPresent) {
        [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_RETURN)
    }
}

function Skip-Step {
    param(
        [string]$Name,
        [string]$Reason
    )
    [void]$script:StepResults.Add([PSCustomObject]@{
        Step    = $Name
        Status  = "SKIPPED ($Reason)"
        Seconds = 0
    })
    Write-Info "--- SKIP  $Name ($Reason)"
}

# ---------------------------------------------------------------------------
# Main execution
# ---------------------------------------------------------------------------

$deskDiag = [PressInsertE2E.NativeDriver]::GetDesktopDiagnostics()
$ThreadDesktopName = $deskDiag[0]
$InputDesktopName = $deskDiag[1]
$script:IsInteractiveDesktop = ($deskDiag[2] -eq "true")
$IsInteractiveDesktop = $script:IsInteractiveDesktop
Write-Info "Desktop diagnostics: ThreadDesktop='$ThreadDesktopName' InputDesktop='$InputDesktopName' Interactive=$IsInteractiveDesktop"
Write-Info "Runner DPI diagnostics: $script:DpiDiag HKL=$([PressInsertE2E.NativeDriver]::GetForegroundKeyboardLayoutHex())"

if (-not $IsInteractiveDesktop -and -not $NonInteractiveSmokeOnly.IsPresent) {
    throw "Non-input Windows desktop detected (ThreadDesktop='$ThreadDesktopName' != InputDesktop='$InputDesktopName'). Real foreground focus (GetForegroundWindow/SetForegroundWindow), SendInput, WH_KEYBOARD_LL Direct Insert, and RegisterHotKey require running on the active interactive desktop (WinSta0\Default). Run directly in an unlocked interactive Windows session, or pass -NonInteractiveSmokeOnly to verify UIA/DB/rendering only (with interactive Steps 3-8 explicitly skipped)."
}

$IsNonInteractiveRun = $NonInteractiveSmokeOnly.IsPresent
$NonInteractiveSkipReason = if ($IsInteractiveDesktop) { "NonInteractiveSmokeOnly requested" } else { "non-input desktop" }
if (-not $IsNonInteractiveRun) {
    Write-Host "[E2E] Interactive desktop E2E active: please keep mouse and keyboard still for ~45s while automated input runs." -ForegroundColor Yellow
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$WindowsNativeRoot = Join-Path $RepoRoot "windows-native"
$SlnPath = Join-Path $WindowsNativeRoot "PressInsert.Native.sln"
$AppBinDir = Join-Path $WindowsNativeRoot "src\PressInsert.App\bin\$Configuration\net10.0-windows"
$FixtureScript = Join-Path $PSScriptRoot "InsertionTargetHost.ps1"

Assert-True (Test-Path $SlnPath) "Solution not found at '$SlnPath'"
Assert-True (Test-Path $FixtureScript) "InsertionTargetHost.ps1 not found at '$FixtureScript'"

if (-not $SkipBuild.IsPresent) {
    Write-Info "Building PressInsert.Native.sln ($Configuration, TreatWarningsAsErrors=true)..."
    & dotnet build $SlnPath -c $Configuration -p:TreatWarningsAsErrors=true
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }
}

Assert-True (Test-Path (Join-Path $AppBinDir "PressInsert.exe")) "Built PressInsert.exe not found in '$AppBinDir'"

$TempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("PressInsert-Native-E2E-" + [Guid]::NewGuid().ToString("N"))
$DataDir = Join-Path $TempRoot "data"
$StageDir = Join-Path $TempRoot "stage"
$FixtureDir = Join-Path $TempRoot "fixtures"
$SnapDir = Join-Path $TempRoot "snaps"
$TargetAStateFile = Join-Path $TempRoot "target-a-state.json"
$TargetAControlFile = Join-Path $TempRoot "target-a-control.txt"
$TargetBStateFile = Join-Path $TempRoot "target-b-state.json"
$TargetBControlFile = Join-Path $TempRoot "target-b-control.txt"
$ActiveTargetStateFile = Join-Path $TempRoot "active-target-state.json"

New-Item -ItemType Directory -Path $DataDir, $StageDir, $FixtureDir, $SnapDir -Force | Out-Null

# Stage built Release output into %TEMP% to avoid host apphost 0xC0000142 policy under C:\code\.
Copy-Item -Path (Join-Path $AppBinDir "*") -Destination $StageDir -Recurse -Force
$StageExe = Join-Path $StageDir "PressInsert.exe"
Assert-True (Test-Path $StageExe) "Staged PressInsert.exe missing at '$StageExe'"

$SamplePngPath = Join-Path $FixtureDir "sample-e2e.png"
New-SamplePngFile -Path $SamplePngPath
$CanonicalPngPath = [System.IO.Path]::GetFullPath($SamplePngPath)

$script:ClipboardTouched = $false
$script:OriginalUserClipboard = $null

$TargetA = $null
$TargetB = $null
$AppProc = $null
$MainWindow = $null
$MainHwnd = [IntPtr]::Zero
$CustomLibName = "E2E Native Library"
$IntroText = "Alpha intro text"
$UrlValue = "https://pressinsert.example.test/docs"
$TemplateText = "Hello {{user}} in {{city}}!"
$IntroId = 1
$UrlId = 2
$FileId = 3
$TemplateId = 4
$TestFailed = $false

try {
    # =======================================================================
    # STEP 1: Launch PressInsert WPF App + Target A + Target B
    # =======================================================================
    Invoke-Step "Step 1: Launch PressInsert WPF app + WinForms Target A & Target B" {
        $script:TargetA = Start-InsertionTarget `
            -FixturePath $FixtureScript `
            -Title "PressInsert E2E Target A" `
            -StateFile $TargetAStateFile `
            -ControlFile $TargetAControlFile `
            -PosX 40 -PosY 40

        $script:TargetB = Start-InsertionTarget `
            -FixturePath $FixtureScript `
            -Title "PressInsert E2E Target B" `
            -RejectFiles `
            -StateFile $TargetBStateFile `
            -ControlFile $TargetBControlFile `
            -PosX 40 -PosY 440

        Write-Info "Target A ready: PID=$($TargetA.Pid) HWND=$($TargetA.HwndHex)"
        Write-Info "Target B ready: PID=$($TargetB.Pid) HWND=$($TargetB.HwndHex) (RejectFiles=True)"

        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile

        $script:AppProc = Start-PressInsertProcess `
            -StageExePath $StageExe `
            -DataDir $DataDir `
            -TargetStateFile $ActiveTargetStateFile

        $script:MainWindow = Find-UiaWindow -ProcessId $AppProc.Id -AutomationId "MainWindow" -TimeoutMs 15000
        $script:MainHwnd = [IntPtr]([int64]$MainWindow.Current.NativeWindowHandle)
        Assert-True ($MainHwnd -ne [IntPtr]::Zero) "MainWindow NativeWindowHandle is zero"
        $mwDpiInfo = [PressInsertE2E.NativeDriver]::GetWindowDpiInfo($MainHwnd)
        $mwRect = $MainWindow.Current.BoundingRectangle
        Write-Info "PressInsert MainWindow ready: PID=$($AppProc.Id) HWND=0x$($MainHwnd.ToInt64().ToString('X')) $mwDpiInfo Rect=($([int][Math]::Round($mwRect.Left)),$([int][Math]::Round($mwRect.Top)),$([int][Math]::Round($mwRect.Width))x$([int][Math]::Round($mwRect.Height)))"

        # Smoke-verify key MainWindow & Tactile Deck controls
        foreach ($aid in @("QuickSettingsBar", "LayoutModeToggleButton", "QuickInsertTriggerButton", "ClipboardMonitorStatusButton", "QuickSettingsToggleButton", "LibraryManagementBar", "SearchBar", "CreateLibraryButton", "CreateContentButton", "ThemeCycleButton", "BottomStatusBar")) {
            $el = Find-UiaDescendant -Root $MainWindow -AutomationId $aid -TimeoutMs 5000
            Assert-True ($null -ne $el) "Required MainWindow element '$aid' missing"
        }
    }

    # =======================================================================
    # STEP 2: Create Custom Library & 4 Content Items via UIA (+ Light/Dark screenshots)
    # =======================================================================
    Invoke-Step "Step 2: Create custom library & Text/URL/File(PNG)/Template contents via UIA" {
        if (-not $IsNonInteractiveRun) {
            Focus-MainWindow -MainHwnd $MainHwnd
        }

        Invoke-UiaElement -Element (Find-UiaDescendant -Root $MainWindow -AutomationId "CreateLibraryButton") -AsyncModal
        Start-Sleep -Milliseconds 150
        $libDlg = Find-UiaWindow -ProcessId $AppProc.Id -AutomationId "LibraryNameDialog" -OwnerWindow $MainWindow -TimeoutMs 8000
        Set-UiaText -Element (Find-UiaDescendant -Root $libDlg -AutomationId "LibraryNameInput") -Value $CustomLibName
        Invoke-UiaElement -Element (Find-UiaDescendant -Root $libDlg -AutomationId "SaveLibraryButton")
        Wait-UiaWindowClosed -ProcessId $AppProc.Id -AutomationId "LibraryNameDialog" -OwnerWindow $MainWindow -TimeoutMs 8000

        # Confirm custom library tab exists
        $libBar = Find-UiaDescendant -Root $MainWindow -AutomationId "LibraryManagementBar"
        $nameCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $CustomLibName)
        $customTab = $libBar.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nameCond)
        Assert-True ($null -ne $customTab) "Custom library tab '$CustomLibName' not found after creation"

        # 1) Text (intro_a, RapidId=1)
        Create-ContentViaUia -AppPid $AppProc.Id -MainWindow $MainWindow `
            -Type "Text" -Payload $IntroText -Alias "intro_a" -Note "E2E intro text" -Tags "e2e, text" `
            -ExpectedRapidId $IntroId | Out-Null

        # 2) URL (site_u, RapidId=2)
        Create-ContentViaUia -AppPid $AppProc.Id -MainWindow $MainWindow `
            -Type "Url" -Payload $UrlValue -Alias "site_u" -Note "E2E docs url" -Tags "e2e, url" `
            -ExpectedRapidId $UrlId | Out-Null

        # 3) File / Image (pic_f, RapidId=3, real PNG)
        Create-ContentViaUia -AppPid $AppProc.Id -MainWindow $MainWindow `
            -Type "File" -Payload $CanonicalPngPath -Alias "pic_f" -Note "E2E sample png" -Tags "e2e, image" `
            -ExpectedRapidId $FileId | Out-Null

        # 4) Text Template (tpl_greet, RapidId=4)
        Create-ContentViaUia -AppPid $AppProc.Id -MainWindow $MainWindow `
            -Type "Text" -Payload $TemplateText -Alias "tpl_greet" -Note "E2E template greeting" -Tags "e2e, template" `
            -ExpectedRapidId $TemplateId | Out-Null

        # Capture MainWindow Light and Dark theme screenshots if requested
        if (-not [string]::IsNullOrWhiteSpace($ScreenshotDir)) {
            $themeBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "ThemeCycleButton"
            for ($i = 0; $i -lt 4; $i++) {
                $label = [string]$themeBtn.Current.Name
                if ($label -match "(Light|浅色)") { break }
                Invoke-UiaElement -Element $themeBtn
                Start-Sleep -Milliseconds 300
            }
            if (-not $IsNonInteractiveRun) { Focus-MainWindow -MainHwnd $MainHwnd }
            Save-OptionalScreenshot -Dir $ScreenshotDir -FileName "01-mainwindow-light.png" -WindowHwnd $MainHwnd -UseDwmBounds $true

            # Cycle once Light -> Dark
            Invoke-UiaElement -Element $themeBtn
            Start-Sleep -Milliseconds 350
            $darkLabel = [string]$themeBtn.Current.Name
            Assert-True ($darkLabel -match "(Dark|深色)") "Expected Dark theme after cycling from Light; got '$darkLabel'"
            if (-not $IsNonInteractiveRun) { Focus-MainWindow -MainHwnd $MainHwnd }
            Save-OptionalScreenshot -Dir $ScreenshotDir -FileName "02-mainwindow-dark.png" -WindowHwnd $MainHwnd -UseDwmBounds $true

            # Switch back to Light for crisp Quick Insert overlay screenshot
            Invoke-UiaElement -Element $themeBtn
            Start-Sleep -Milliseconds 250
            Invoke-UiaElement -Element $themeBtn
            Start-Sleep -Milliseconds 250
        }
    }

    if ($IsNonInteractiveRun) {
        Invoke-Step "Step 2B: Tactile Deck cross-process UIA verification (Layout Toggle, Utility Drawer, Inline Alias, QuickInsert Preview)" {
            # 1) Verify LayoutModeToggleButton switches Single-Column -> Two-Pane Split -> Single-Column
            $layoutBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "LayoutModeToggleButton" -TimeoutMs 5000
            $libRectSingle = (Find-UiaDescendant -Root $MainWindow -AutomationId "LibraryManagementBar" -TimeoutMs 5000).Current.BoundingRectangle
            Assert-True ($libRectSingle.Width -gt $libRectSingle.Height) "Expected horizontal LibraryManagementBar in default Single-Column mode (rect=$libRectSingle)"
            Invoke-UiaElement -Element $layoutBtn
            Start-Sleep -Milliseconds 250
            $libRectSplit = (Find-UiaDescendant -Root $MainWindow -AutomationId "LibraryManagementBar" -TimeoutMs 5000).Current.BoundingRectangle
            Assert-True ($libRectSplit.Height -gt $libRectSplit.Width) "Expected vertical LibraryManagementBar rail in Two-Pane Split mode (rect=$libRectSplit)"
            Invoke-UiaElement -Element $layoutBtn
            Start-Sleep -Milliseconds 250
            $libRectRestored = (Find-UiaDescendant -Root $MainWindow -AutomationId "LibraryManagementBar" -TimeoutMs 5000).Current.BoundingRectangle
            Assert-True ($libRectRestored.Width -gt $libRectRestored.Height) "Expected horizontal LibraryManagementBar restored after second toggle (rect=$libRectRestored)"
            Write-Info ("  Verified LayoutModeToggleButton: single=({0}x{1}) -> split=({2}x{3}) -> single=({4}x{5})" -f `
                [int]$libRectSingle.Width, [int]$libRectSingle.Height, [int]$libRectSplit.Width, [int]$libRectSplit.Height, [int]$libRectRestored.Width, [int]$libRectRestored.Height)

            # 2) Verify Utility Drawer exposes SkinCycleButton & LanguageToggleButton
            $drawerBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "QuickSettingsToggleButton" -TimeoutMs 5000
            Invoke-UiaElement -Element $drawerBtn
            Start-Sleep -Milliseconds 250
            $skinBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "SkinCycleButton" -TimeoutMs 5000
            $langBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "LanguageToggleButton" -TimeoutMs 5000
            Assert-True ($null -ne $skinBtn -and $null -ne $langBtn) "Utility drawer missing SkinCycleButton or LanguageToggleButton"
            Write-Info ("  Verified Utility Drawer controls: Skin='{0}' Lang='{1}'" -f $skinBtn.Current.Name, $langBtn.Current.Name)
            Invoke-UiaElement -Element $drawerBtn
            Start-Sleep -Milliseconds 150

            # 3) Verify Inline Alias button opens InlineAliasInput cross-process and preserves value on focus loss
            $card1 = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$IntroId" -TimeoutMs 5000
            $editAliasBtn = Find-UiaDescendant -Root $card1 -AutomationId "EditAliasButton" -TimeoutMs 5000
            Assert-True ([string]$editAliasBtn.Current.Name -match "intro_a") "Expected EditAliasButton on ContentCard_1 to display intro_a (got '$($editAliasBtn.Current.Name)')"
            Invoke-UiaElement -Element $editAliasBtn
            Start-Sleep -Milliseconds 200
            $inlineAliasInput = Find-UiaDescendant -Root $card1 -AutomationId "InlineAliasInput" -TimeoutMs 5000
            $valPatObj = $null
            Assert-True ($inlineAliasInput.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$valPatObj)) "InlineAliasInput missing ValuePattern"
            $aliasVal = ([System.Windows.Automation.ValuePattern]$valPatObj).Current.Value
            Assert-EqualExact -Actual $aliasVal -Expected "intro_a" -Context "InlineAliasInput prefilled value"
            Write-Info "  Verified inline alias editor opens via UIA (value='intro_a')"

            # 4) Verify QuickInsertTriggerButton exposes InputIndicatorOverlay, InputIndicatorExpression & InputIndicatorPreview cross-process
            $qiTriggerBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "QuickInsertTriggerButton" -TimeoutMs 5000
            Invoke-UiaElement -Element $qiTriggerBtn
            Start-Sleep -Milliseconds 300
            $qiOverlay = Find-UiaDescendant -Root $MainWindow -AutomationId "InputIndicatorOverlay" -TimeoutMs 5000
            $qiExpr = Find-UiaDescendant -Root $MainWindow -AutomationId "InputIndicatorExpression" -TimeoutMs 5000
            $qiPreview = Find-UiaDescendant -Root $MainWindow -AutomationId "InputIndicatorPreview" -TimeoutMs 5000
            Assert-True ($null -ne $qiOverlay -and $null -ne $qiExpr -and $null -ne $qiPreview) "QuickInsert overlay or UIA preview bridge missing cross-process"
            $qiPreviewName = [string]$qiPreview.Current.Name
            Assert-True (-not [string]::IsNullOrWhiteSpace($qiPreviewName)) "Cross-process InputIndicatorPreview.Current.Name is empty"
            Assert-True (-not $qiPreview.Current.IsOffscreen) "Cross-process InputIndicatorPreview unexpectedly marked Offscreen"
            Write-Info ("  Verified cross-process InputIndicatorPreview readable: [" + (Format-RedactedSummary -Value $qiPreviewName) + "] Offscreen=$($qiPreview.Current.IsOffscreen)")
        }

        Skip-Step "Step 3: Ordered Multi-Select (Ctrl+Click Card 2 -> Card 1) + Enter into Target A" $NonInteractiveSkipReason
        Skip-Step "Step 4: Quick Insert combo (intro_a+pic_f), InputIndicatorPreview & Text+CF_HDROP paste" $NonInteractiveSkipReason
        Skip-Step "Step 5: Target B CF_HDROP rejection ([FILE_REJECTED]) + Missing File clean skip" $NonInteractiveSkipReason
        Skip-Step "Step 6: Direct Insert (--, =-, *-) in real focused Target A via real keystrokes" $NonInteractiveSkipReason
        Skip-Step "Step 7: Direct Insert Text Template (--tpl_greet) + TemplateVariablesWindow whitespace preservation" $NonInteractiveSkipReason
        Skip-Step "Step 8: Target switch A -> B -> A & Global Hotkey Ctrl+Alt+I capturing Target B without override" $NonInteractiveSkipReason
    } else {

    # =======================================================================
    # STEP 3: Ordered Multi-Select (Ctrl+Click) + Enter into Target A
    # =======================================================================
    Invoke-Step "Step 3: Ordered Multi-Select (Ctrl+Click Card 2 -> Card 1) + Enter into Target A" {
        Send-TargetCommand -Target $TargetA -Command "clear"
        Send-TargetCommand -Target $TargetB -Command "clear"
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile

        $sentinel = "PI_E2E_CLIPBOARD_SENTINEL_STEP3"
        Set-ClipboardSentinel -Sentinel $sentinel

        Focus-MainWindow -MainHwnd $MainHwnd
        # Clear any existing selection
        [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_ESCAPE)
        Start-Sleep -Milliseconds 120

        $contentList = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentList"

        # Click Card 2 first (#1), verify single selection via UIA ItemStatus before Ctrl+Clicking Card 1.
        $card2 = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$UrlId"
        Click-UiaCard -CardElement $card2 -ScrollContainer $contentList -MainWindow $MainWindow
        Wait-UiaCardSelectionStatuses -MainWindow $MainWindow -MainHwnd $MainHwnd `
            -ExpectedStatuses @{ $IntroId = ""; $UrlId = "selected"; $FileId = ""; $TemplateId = "" } `
            -Context "Step 3 after clicking Card 2 (site_u)" `
            -TimeoutMs 2500

        # Re-query Card 1 fresh (in case Card 2 click scrolled ContentList or raised SelectionCommandDock), then Ctrl+Click Card 1 (#2).
        $card1 = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$IntroId"
        Click-UiaCard -CardElement $card1 -ScrollContainer $contentList -MainWindow $MainWindow -WithCtrl
        Wait-UiaCardSelectionStatuses -MainWindow $MainWindow -MainHwnd $MainHwnd `
            -ExpectedStatuses @{ $IntroId = "#2"; $UrlId = "#1"; $FileId = ""; $TemplateId = "" } `
            -Context "Step 3 after Ctrl+Click Card 1 (intro_a) -> expected Card 2=#1, Card 1=#2" `
            -TimeoutMs 2500

        Write-Info "  Verified UIA ordered multi-select: ContentCard_$UrlId='#1', ContentCard_$IntroId='#2'"
        Start-Sleep -Milliseconds 120
        [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_RETURN)

        $expected = "$UrlValue $IntroText"
        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $expected } `
            -Description ("Ordered Multi-Select payload (" + (Format-RedactedSummary -Value $expected) + ")") `
            -TimeoutMs 8000 | Out-Null

        $snapB = Get-TargetSnapshot -Target $TargetB -TempDir $SnapDir
        Assert-EqualExact -Actual $snapB.text -Expected "" -Context "Step 3 inactive Target B must remain empty"
        Wait-ClipboardRestored -Expected $sentinel -Context "Step 3"
    }

    # =======================================================================
    # STEP 4: Quick Insert Combo (intro_a+pic_f) + InputIndicatorPreview + Screenshot
    # =======================================================================
    Invoke-Step "Step 4: Quick Insert combo (intro_a+pic_f), InputIndicatorPreview & Text+CF_HDROP paste" {
        Send-TargetCommand -Target $TargetA -Command "clear"
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile

        $sentinel = "PI_E2E_CLIPBOARD_SENTINEL_STEP4"
        Set-ClipboardSentinel -Sentinel $sentinel

        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "intro_a+pic_f"

        $previewEl = Find-UiaDescendant -Root $MainWindow -AutomationId "InputIndicatorPreview" -TimeoutMs 5000
        $previewText = ""
        $swPrev = [System.Diagnostics.Stopwatch]::StartNew()
        while ($swPrev.ElapsedMilliseconds -lt 3500) {
            try {
                $previewText = [string]$previewEl.Current.Name
                if ($previewText.Contains($IntroText) -and ($previewText -match "1\s*(file|个文件)")) {
                    break
                }
            } catch {
                # Ignore transient UIA property read while overlay refreshes.
            }
            Start-Sleep -Milliseconds 80
        }
        $previewSummary = Format-RedactedSummary -Value $previewText
        $qiDiag = Get-QuickInsertDiagnostics -MainWindow $MainWindow
        Write-Info "InputIndicatorPreview = [$previewSummary] ($qiDiag)"
        Assert-True ($previewText.Contains($IntroText)) "InputIndicatorPreview missing intro text ($previewSummary; $qiDiag)"
        Assert-True ($previewText -match "1\s*(file|个文件)") "InputIndicatorPreview missing file summary ($previewSummary; $qiDiag)"

        if (-not [string]::IsNullOrWhiteSpace($ScreenshotDir)) {
            Save-OptionalScreenshot -Dir $ScreenshotDir -FileName "03-quick-insert-overlay.png" -WindowHwnd $MainHwnd -UseDwmBounds $true
        }

        [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_RETURN)

        $expectedCombo = "${IntroText}FILE:$CanonicalPngPath"
        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $expectedCombo } `
            -Description ("Quick Insert Text+File combo (" + (Format-RedactedSummary -Value $expectedCombo) + ")") `
            -TimeoutMs 8000 | Out-Null

        $snapB4 = Get-TargetSnapshot -Target $TargetB -TempDir $SnapDir
        Assert-EqualExact -Actual $snapB4.text -Expected "" -Context "Step 4 inactive Target B must remain empty"
        Wait-ClipboardRestored -Expected $sentinel -Context "Step 4"
    }

    # =======================================================================
    # STEP 5: Target B File Rejection + Missing File Skip
    # =======================================================================
    Invoke-Step "Step 5: Target B CF_HDROP rejection ([FILE_REJECTED]) + Missing File clean skip" {
        # 5A: Target B rejects CF_HDROP, leaves text empty, marks title [FILE_REJECTED], clipboard restored
        Send-TargetCommand -Target $TargetA -Command "clear"
        Send-TargetCommand -Target $TargetB -Command "clear"
        Set-ActiveTargetOverride -Target $TargetB -ActiveStateFile $ActiveTargetStateFile

        $sentinel5a = "PI_E2E_CLIPBOARD_SENTINEL_STEP5A"
        Set-ClipboardSentinel -Sentinel $sentinel5a

        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "pic_f" -PressEnter

        $snapB = Wait-TargetSnapshotMatch -Target $TargetB -TempDir $SnapDir `
            -Predicate { param($s) ([string]$s.title).Contains("[FILE_REJECTED]") -and ($s.fileRejectedCount -ge 1) } `
            -Description "Target B [FILE_REJECTED] marker" `
            -TimeoutMs 8000

        Assert-EqualExact -Actual $snapB.text -Expected "" -Context "Step 5A Target B text must remain unchanged on file rejection"
        $snapA = Get-TargetSnapshot -Target $TargetA -TempDir $SnapDir
        Assert-EqualExact -Actual $snapA.text -Expected "" -Context "Step 5A inactive Target A must remain empty"
        Wait-ClipboardRestored -Expected $sentinel5a -Context "Step 5A"

        # 5B: Delete temp PNG on disk while retaining DB record -> combo skips missing file cleanly
        Remove-Item -Path $SamplePngPath -Force
        Assert-True (-not (Test-Path $SamplePngPath)) "Failed to delete temp PNG '$SamplePngPath'"

        Send-TargetCommand -Target $TargetA -Command "clear"
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile

        $sentinel5b = "PI_E2E_CLIPBOARD_SENTINEL_STEP5B"
        Set-ClipboardSentinel -Sentinel $sentinel5b

        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "intro_a+pic_f" -PressEnter

        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $IntroText } `
            -Description ("Step 5B combo with missing file inserts text only (" + (Format-RedactedSummary -Value $IntroText) + ")") `
            -TimeoutMs 6000 | Out-Null

        Wait-ClipboardRestored -Expected $sentinel5b -Context "Step 5B combo missing file"

        # 5C: Missing file alone skips cleanly without crashing, target untouched, clipboard preserved
        Send-TargetCommand -Target $TargetA -Command "clear"
        $sentinel5c = "PI_E2E_CLIPBOARD_SENTINEL_STEP5C"
        Set-ClipboardSentinel -Sentinel $sentinel5c

        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "pic_f" -PressEnter
        Start-Sleep -Milliseconds 800

        Assert-True (-not $AppProc.HasExited) "PressInsert exited unexpectedly on missing-file-only insert"
        $snapA5c = Get-TargetSnapshot -Target $TargetA -TempDir $SnapDir
        Assert-EqualExact -Actual $snapA5c.text -Expected "" -Context "Step 5C missing-file-only leaves target empty"
        Wait-ClipboardRestored -Expected $sentinel5c -Context "Step 5C missing-file-only"
    }

    # =======================================================================
    # STEP 6: Direct Insert (--, =-, *-) in Real Focused Target A
    # =======================================================================
    Invoke-Step "Step 6: Direct Insert (--, =-, *-) in real focused Target A via real keystrokes" {
        $directCases = @(
            @{ Label = "Direct '--intro_a'";     Typed = "--intro_a";         Expected = $IntroText }
            @{ Label = "Direct '=-$UrlId'";      Typed = "=-$UrlId";          Expected = $UrlValue }
            @{ Label = "Direct '*-intro_a+$UrlId'"; Typed = "*-intro_a+$UrlId"; Expected = "$IntroText $UrlValue" }
        )

        foreach ($tc in $directCases) {
            Send-TargetCommand -Target $TargetA -Command "clear"
            Focus-TargetWindow -Target $TargetA
            Wait-ForegroundHwnd -ExpectedHwnd $TargetA.Hwnd -Context ("Step 6 pre-type focus (" + $tc.Label + ")") -TimeoutMs 3000
            Start-Sleep -Milliseconds 160

            $sentinel = "PI_E2E_CLIPBOARD_STEP6_" + ([Guid]::NewGuid().ToString("N").Substring(0, 8))
            Set-ClipboardSentinel -Sentinel $sentinel

            [PressInsertE2E.NativeDriver]::SendAsciiKeystrokes($tc.Typed, 40)
            Start-Sleep -Milliseconds 160
            [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_RETURN)

            Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
                -Predicate { param($s) $s.text -ceq $tc.Expected } `
                -Description ("$($tc.Label) (" + (Format-RedactedSummary -Value $tc.Expected) + ")") `
                -TimeoutMs 8000 | Out-Null

            Wait-ClipboardRestored -Expected $sentinel -Context $tc.Label
            Write-Info ("  Verified $($tc.Label) => [" + (Format-RedactedSummary -Value $tc.Expected) + "]")
            Start-Sleep -Milliseconds 180
        }
    }

    # =======================================================================
    # STEP 7: Direct Insert Text Template (--tpl_greet) + Detached TemplateVariablesWindow
    # =======================================================================
    Invoke-Step "Step 7: Direct Insert Text Template (--tpl_greet) + TemplateVariablesWindow whitespace preservation" {
        Send-TargetCommand -Target $TargetA -Command "clear"
        Focus-TargetWindow -Target $TargetA
        Wait-ForegroundHwnd -ExpectedHwnd $TargetA.Hwnd -Context "Step 7 pre-type focus" -TimeoutMs 3000
        Start-Sleep -Milliseconds 160

        $sentinel = "PI_E2E_CLIPBOARD_SENTINEL_STEP7"
        Set-ClipboardSentinel -Sentinel $sentinel

        [PressInsertE2E.NativeDriver]::SendAsciiKeystrokes("--tpl_greet", 40)
        Start-Sleep -Milliseconds 160
        [PressInsertE2E.NativeDriver]::SendKeyCombo(@(), [PressInsertE2E.NativeDriver]::VK_RETURN)

        $tplWin = Find-UiaWindow -ProcessId $AppProc.Id -AutomationId "TemplateVariablesWindow" -TimeoutMs 10000
        $tplHwnd = [IntPtr]([int64]$tplWin.Current.NativeWindowHandle)
        Assert-True ($tplHwnd -ne [IntPtr]::Zero) "TemplateVariablesWindow HWND is zero"
        Write-Info "TemplateVariablesWindow opened: HWND=0x$($tplHwnd.ToInt64().ToString('X'))"

        $userVal = "  Alice  "
        $cityVal = " Tokyo "
        $expectedRendered = "Hello " + $userVal + " in " + $cityVal + "!"

        $userInput = Find-UiaDescendant -Root $tplWin -AutomationId "TemplateVarInput_user" -TimeoutMs 5000
        $cityInput = Find-UiaDescendant -Root $tplWin -AutomationId "TemplateVarInput_city" -TimeoutMs 5000

        Set-UiaText -Element $userInput -Value $userVal
        Set-UiaText -Element $cityInput -Value $cityVal

        if (-not [string]::IsNullOrWhiteSpace($ScreenshotDir)) {
            [PressInsertE2E.NativeDriver]::ForceForeground($tplHwnd) | Out-Null
            Save-OptionalScreenshot -Dir $ScreenshotDir -FileName "04-template-variables-window.png" -WindowHwnd $tplHwnd -UseDwmBounds $false
        }

        $confirmBtn = Find-UiaDescendant -Root $tplWin -AutomationId "TemplateConfirmButton" -TimeoutMs 5000
        Invoke-UiaElement -Element $confirmBtn

        Wait-UiaWindowClosed -ProcessId $AppProc.Id -AutomationId "TemplateVariablesWindow" -TimeoutMs 8000

        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $expectedRendered } `
            -Description ("Rendered template with exact leading/trailing spaces (" + (Format-RedactedSummary -Value $expectedRendered) + ")") `
            -TimeoutMs 8000 | Out-Null

        Wait-ClipboardRestored -Expected $sentinel -Context "Step 7"
    }

    # =======================================================================
    # STEP 8: Target Switch A -> B -> A + Global Hotkey Ctrl+Alt+I without Override File
    # =======================================================================
    Invoke-Step "Step 8: Target switch A -> B -> A & Global Hotkey Ctrl+Alt+I capturing Target B without override" {
        # 8A: Target Switch A -> B -> A
        Send-TargetCommand -Target $TargetA -Command "clear"
        Send-TargetCommand -Target $TargetB -Command "clear"

        # 8A-1 -> Target A
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile
        $s8a1 = "PI_E2E_CLIPBOARD_STEP8A_1"
        Set-ClipboardSentinel -Sentinel $s8a1
        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "intro_a" -PressEnter
        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $IntroText } -Description "Step 8A-1 Target A" | Out-Null
        Assert-EqualExact -Actual (Get-TargetSnapshot -Target $TargetB -TempDir $SnapDir).text -Expected "" -Context "Step 8A-1 Target B untouched"
        Wait-ForegroundHwnd -ExpectedHwnd $TargetA.Hwnd -Context "Step 8A-1 focus returned to Target A"
        Wait-ClipboardRestored -Expected $s8a1 -Context "Step 8A-1"

        # 8A-2 -> Target B
        Set-ActiveTargetOverride -Target $TargetB -ActiveStateFile $ActiveTargetStateFile
        $s8a2 = "PI_E2E_CLIPBOARD_STEP8A_2"
        Set-ClipboardSentinel -Sentinel $s8a2
        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "site_u" -PressEnter
        Wait-TargetSnapshotMatch -Target $TargetB -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $UrlValue } -Description "Step 8A-2 Target B" | Out-Null
        Assert-EqualExact -Actual (Get-TargetSnapshot -Target $TargetA -TempDir $SnapDir).text -Expected $IntroText -Context "Step 8A-2 Target A untouched"
        Wait-ForegroundHwnd -ExpectedHwnd $TargetB.Hwnd -Context "Step 8A-2 focus returned to Target B"
        Wait-ClipboardRestored -Expected $s8a2 -Context "Step 8A-2"

        # 8A-3 -> Back to Target A
        Send-TargetCommand -Target $TargetA -Command "clear"
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile
        $s8a3 = "PI_E2E_CLIPBOARD_STEP8A_3"
        Set-ClipboardSentinel -Sentinel $s8a3
        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "site_u" -PressEnter
        Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $UrlValue } -Description "Step 8A-3 Target A" | Out-Null
        Assert-EqualExact -Actual (Get-TargetSnapshot -Target $TargetB -TempDir $SnapDir).text -Expected $UrlValue -Context "Step 8A-3 Target B untouched"
        Wait-ForegroundHwnd -ExpectedHwnd $TargetA.Hwnd -Context "Step 8A-3 focus returned to Target A"
        Wait-ClipboardRestored -Expected $s8a3 -Context "Step 8A-3"

        # 8B: Remove E2E target-state override file, hide MainWindow, focus Target B, invoke global Ctrl+Alt+I!
        if (Test-Path $ActiveTargetStateFile) {
            Remove-Item -Path $ActiveTargetStateFile -Force
        }
        Assert-True (-not (Test-Path $ActiveTargetStateFile)) "Active target state file still exists before Step 8B"

        Send-TargetCommand -Target $TargetA -Command "clear"
        Send-TargetCommand -Target $TargetB -Command "clear"

        # Hide MainWindow to tray via WindowPattern.Close() to exercise true global hotkey wake + foreground capture.
        $winPatternObj = $null
        if ($MainWindow.TryGetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern, [ref]$winPatternObj)) {
            ([System.Windows.Automation.WindowPattern]$winPatternObj).Close()
            $swHide = [System.Diagnostics.Stopwatch]::StartNew()
            while ($swHide.ElapsedMilliseconds -lt 3000 -and [PressInsertE2E.NativeDriver]::IsWindowVisible($MainHwnd)) {
                Start-Sleep -Milliseconds 60
            }
            Assert-True (-not [PressInsertE2E.NativeDriver]::IsWindowVisible($MainHwnd)) "MainWindow did not hide to tray after WindowPattern.Close()"
        }

        Focus-TargetWindow -Target $TargetB
        Wait-ForegroundHwnd -ExpectedHwnd $TargetB.Hwnd -Context "Step 8B Target B foreground before Ctrl+Alt+I" -TimeoutMs 3000
        Start-Sleep -Milliseconds 350

        $s8b = "PI_E2E_CLIPBOARD_STEP8B"
        Set-ClipboardSentinel -Sentinel $s8b

        # Fire production global hotkey Ctrl+Alt+I while Target B is in the foreground.
        [PressInsertE2E.NativeDriver]::SendKeyCombo(
            @([PressInsertE2E.NativeDriver]::VK_LCONTROL, [PressInsertE2E.NativeDriver]::VK_LMENU),
            [PressInsertE2E.NativeDriver]::VK_I)

        # Wait for MainWindow to wake and become visible/foreground.
        $swWake = [System.Diagnostics.Stopwatch]::StartNew()
        while ($swWake.ElapsedMilliseconds -lt 6000) {
            if ([PressInsertE2E.NativeDriver]::IsWindowVisible($MainHwnd) -and
                [PressInsertE2E.NativeDriver]::GetForegroundWindow() -eq $MainHwnd) {
                break
            }
            Start-Sleep -Milliseconds 80
        }
        Assert-True ([PressInsertE2E.NativeDriver]::IsWindowVisible($MainHwnd)) "Global hotkey Ctrl+Alt+I did not show MainWindow"
        Wait-ForegroundHwnd -ExpectedHwnd $MainHwnd -Context "Step 8B Ctrl+Alt+I focused MainWindow" -TimeoutMs 3000
        Start-Sleep -Milliseconds 250

        # Refresh MainWindow UIA reference and insert via Quick Insert without any target-state file!
        $script:MainWindow = Find-UiaWindow -ProcessId $AppProc.Id -AutomationId "MainWindow" -TimeoutMs 5000
        Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "intro_a" -PressEnter

        Wait-TargetSnapshotMatch -Target $TargetB -TempDir $SnapDir `
            -Predicate { param($s) $s.text -ceq $IntroText } `
            -Description ("Step 8B Ctrl+Alt+I captured Target B (" + (Format-RedactedSummary -Value $IntroText) + ")") `
            -TimeoutMs 8000 | Out-Null

        Assert-EqualExact -Actual (Get-TargetSnapshot -Target $TargetA -TempDir $SnapDir).text -Expected "" -Context "Step 8B Target A must remain untouched"
        Wait-ForegroundHwnd -ExpectedHwnd $TargetB.Hwnd -Context "Step 8B focus returned to Target B"
        Wait-ClipboardRestored -Expected $s8b -Context "Step 8B"
    }
    } # end interactive Steps 3-8

    # =======================================================================
    # STEP 9: SQLite pi.db Persistence Across App Cold Restart
    # =======================================================================
    Invoke-Step "Step 9: SQLite pi.db persistence across cold restart & post-restart insert" {
        $dbPath = Join-Path $DataDir "pi.db"
        $walPath = "$dbPath-wal"
        Assert-True (Test-Path $dbPath) "SQLite database missing at '$dbPath'"
        $dbSize = (Get-Item $dbPath).Length
        $walSize = if (Test-Path $walPath) { (Get-Item $walPath).Length } else { 0 }
        Assert-True (($dbSize + $walSize) -gt 4096) "SQLite database + WAL looks empty (db=$dbSize, wal=$walSize)"
        Write-Info "Verified SQLite DB before restart: $dbPath (db=$dbSize bytes, wal=$walSize bytes)"

        # Stop first instance cleanly
        if ($null -ne $AppProc -and -not $AppProc.HasExited) {
            Stop-Process -Id $AppProc.Id -Force -ErrorAction SilentlyContinue
            $AppProc.WaitForExit(5000) | Out-Null
        }
        Start-Sleep -Milliseconds 600

        # Restore target override for post-restart insertion check
        Set-ActiveTargetOverride -Target $TargetA -ActiveStateFile $ActiveTargetStateFile
        Send-TargetCommand -Target $TargetA -Command "clear"

        # Relaunch against the same isolated PRESSINSERT_DATA_DIR
        $script:AppProc = Start-PressInsertProcess `
            -StageExePath $StageExe `
            -DataDir $DataDir `
            -TargetStateFile $ActiveTargetStateFile

        $script:MainWindow = Find-UiaWindow -ProcessId $AppProc.Id -AutomationId "MainWindow" -TimeoutMs 15000
        $script:MainHwnd = [IntPtr]([int64]$MainWindow.Current.NativeWindowHandle)
        if (-not $IsNonInteractiveRun) {
            Focus-MainWindow -MainHwnd $MainHwnd
        }

        # Locate persisted custom library tab and load persisted cards
        $libBar = Find-UiaDescendant -Root $MainWindow -AutomationId "LibraryManagementBar" -TimeoutMs 8000
        $nameCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $CustomLibName)
        $customTab = $libBar.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nameCond)
        Assert-True ($null -ne $customTab) "Persisted custom library tab '$CustomLibName' not found after restart"
        if ($IsNonInteractiveRun) {
            # On non-input desktops raw mouse clicks cannot activate non-foreground windows; toggle SearchScope
            # to Global via UIA InvokePattern so SearchResultsList surfaces all persisted cards across libraries.
            $scopeBtn = Find-UiaDescendant -Root $MainWindow -AutomationId "SearchScopeButton" -TimeoutMs 5000
            Invoke-UiaElement -Element $scopeBtn
        } else {
            Click-UiaCenter -Element $customTab
        }
        Start-Sleep -Milliseconds 300

        # Verify all 4 persisted cards reload cleanly
        foreach ($rid in @($IntroId, $UrlId, $FileId, $TemplateId)) {
            $card = Find-UiaDescendant -Root $MainWindow -AutomationId "ContentCard_$rid" -TimeoutMs 8000
            Assert-True ($null -ne $card) "Persisted ContentCard_$rid missing after restart"
        }

        if (-not $IsNonInteractiveRun) {
            # Verify insertion still works cleanly after restart + clipboard restored
            $s9 = "PI_E2E_CLIPBOARD_STEP9"
            Set-ClipboardSentinel -Sentinel $s9
            Invoke-QuickInsertInMainWindow -MainHwnd $MainHwnd -MainWindow $MainWindow -Expression "intro_a" -PressEnter
            Wait-TargetSnapshotMatch -Target $TargetA -TempDir $SnapDir `
                -Predicate { param($s) $s.text -ceq $IntroText } `
                -Description "Step 9 post-restart Quick Insert" | Out-Null
            Wait-ClipboardRestored -Expected $s9 -Context "Step 9"
        }
    }

    # =======================================================================
    # STEP 10: Verify Screenshots (when enabled) & Inspect pi-native.log
    # =======================================================================
    Invoke-Step "Step 10: Verify screenshots & zero runtime errors in pi-native.log" {
        if (-not [string]::IsNullOrWhiteSpace($ScreenshotDir)) {
            $expectedShots = if ($IsNonInteractiveRun) {
                @(
                    "01-mainwindow-light.png",
                    "02-mainwindow-dark.png"
                )
            } else {
                @(
                    "01-mainwindow-light.png",
                    "02-mainwindow-dark.png",
                    "03-quick-insert-overlay.png",
                    "04-template-variables-window.png"
                )
            }
            foreach ($shot in $expectedShots) {
                $full = Join-Path $ScreenshotDir $shot
                Assert-True (Test-Path $full) "Expected screenshot missing: '$full'"
                Assert-True ((Get-Item $full).Length -gt 4096) "Screenshot '$full' is unexpectedly small"
            }
        }

        $logPath = Join-Path $DataDir "Logs\pi-native.log"
        Assert-True (Test-Path $logPath) "Isolated log file missing at '$logPath' (expected PRESSINSERT_DATA_DIR\Logs\pi-native.log)"

        $lines = @(Get-Content -Path $logPath -Encoding UTF8 -ErrorAction Stop)
        Assert-True ($lines.Count -gt 0) "Isolated log file '$logPath' is empty"

        $recentErrors = New-Object System.Collections.ArrayList
        foreach ($line in $lines) {
            if ($line -match "^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\s+\[(ERROR)\]") {
                $ts = $null
                if ([DateTime]::TryParseExact($Matches[1], "yyyy-MM-dd HH:mm:ss.fff",
                        [System.Globalization.CultureInfo]::InvariantCulture,
                        [System.Globalization.DateTimeStyles]::None, [ref]$ts)) {
                    if ($ts -ge $script:RunStartTime.AddSeconds(-1)) {
                        [void]$recentErrors.Add($line)
                    }
                }
            }
        }
        if ($recentErrors.Count -gt 0) {
            throw "Detected $($recentErrors.Count) [ERROR] entry(ies) in isolated pi-native.log during E2E run:`n$($recentErrors -join "`n")"
        }
        Write-Info "Verified isolated pi-native.log ($($lines.Count) lines): 0 [ERROR] entries during E2E run."
    }
} catch {
    $TestFailed = $true
    Write-Host ""
    Write-Host "==================== E2E FAILURE ====================" -ForegroundColor Red
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkYellow
    $logPath = Join-Path $DataDir "Logs\pi-native.log"
    if (Test-Path $logPath) {
        Write-Host "--- Tail of isolated pi-native.log ---" -ForegroundColor Yellow
        Get-Content -Path $logPath -Tail 40 -ErrorAction SilentlyContinue | ForEach-Object { Write-Host $_ }
    }
    Write-Host "=====================================================" -ForegroundColor Red
    throw
} finally {
    Write-Info "Cleaning up spawned processes and temporary artifacts..."
    [PressInsertE2E.NativeDriver]::ReleaseAllModifiers()

    if ($null -ne $AppProc) {
        try {
            if (-not $AppProc.HasExited) {
                Stop-Process -Id $AppProc.Id -Force -ErrorAction SilentlyContinue
                $AppProc.WaitForExit(3000) | Out-Null
            }
        } catch {}
    }

    foreach ($t in @($TargetA, $TargetB)) {
        if ($null -ne $t) {
            try {
                if (-not $t.Process.HasExited) {
                    Write-Utf8NoBom -Path $t.ControlFile -Content "exit"
                    if (-not $t.Process.WaitForExit(2500)) {
                        Stop-Process -Id $t.Process.Id -Force -ErrorAction SilentlyContinue
                    }
                }
            } catch {
                try {
                    if (-not $t.Process.HasExited) {
                        Stop-Process -Id $t.Process.Id -Force -ErrorAction SilentlyContinue
                    }
                } catch {}
            }
        }
    }

    if ($script:ClipboardTouched -and ($null -ne $script:OriginalUserClipboard)) {
        try {
            [PressInsertE2E.NativeDriver]::SetClipboardText($script:OriginalUserClipboard) | Out-Null
        } catch {}
    }

    if (-not ($TestFailed -and $KeepTempOnFailure.IsPresent)) {
        if (Test-Path $TempRoot) {
            Remove-Item -Path $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    } else {
        Write-Info "Preserved temp directory for debugging: $TempRoot"
    }
}

Write-Host ""
Write-Host "================ PressInsert Windows Native E2E Summary ================" -ForegroundColor Green
foreach ($row in $script:StepResults) {
    $color = if ($row.Status -like "PASS*") { "Green" } else { "Yellow" }
    Write-Host ("  [{0}] {1} ({2}s)" -f $row.Status, $row.Step, $row.Seconds) -ForegroundColor $color
}
if ($IsNonInteractiveRun) {
    Write-Host "  NOTE: Partial run (-NonInteractiveSmokeOnly on desktop '$ThreadDesktopName'). Re-run on active WinSta0\Default for full Steps 3-8." -ForegroundColor Yellow
}
if ($script:CapturedScreenshots.Count -gt 0) {
    Write-Host "  Screenshots:" -ForegroundColor Cyan
    foreach ($s in $script:CapturedScreenshots) {
        Write-Host "    - $s" -ForegroundColor Cyan
    }
}
Write-Host "========================================================================" -ForegroundColor Green
exit 0
