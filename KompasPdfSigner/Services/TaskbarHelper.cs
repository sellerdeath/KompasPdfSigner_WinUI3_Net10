using System;
using System.Runtime.InteropServices;

namespace KompasPdfSigner.Services
{
    public enum TaskbarProgressState
    {
        None = 0,
        Indeterminate = 1,
        Normal = 2,
        Error = 4,
        Paused = 8
    }

    /// <summary>
    /// Нативное управление панелью задач Windows (ITaskbarList3, FlashWindowEx) и системной темой рамки окна (DWM) для WinUI 3.
    /// </summary>
    public static class TaskbarHelper
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        private const uint FLASHW_STOP = 0;
        private const uint FLASHW_ALL = 3;
        private const uint FLASHW_TIMERNOFG = 12;

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;

        public static bool IsWindows11OrGreater =>
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int X,
            int Y,
            int cx,
            int cy,
            uint uFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [ComImport]
        [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITaskbarList3
        {
            [PreserveSig] int HrInit();
            [PreserveSig] int AddTab(IntPtr hwnd);
            [PreserveSig] int DeleteTab(IntPtr hwnd);
            [PreserveSig] int ActivateTab(IntPtr hwnd);
            [PreserveSig] int SetActiveAlt(IntPtr hwnd);
            [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
            [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
            [PreserveSig] int SetProgressState(IntPtr hwnd, int tbpFlags);
        }

        [ComImport]
        [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        [ClassInterface(ClassInterfaceType.None)]
        private class TaskbarListComObject { }

        private static ITaskbarList3 _taskbarList;
        private static bool _taskbarInitFailed;

        private static ITaskbarList3 GetTaskbarList()
        {
            if (_taskbarInitFailed)
                return null;

            if (_taskbarList == null)
            {
                try
                {
                    var obj = (ITaskbarList3)new TaskbarListComObject();
                    obj.HrInit();
                    _taskbarList = obj;
                }
                catch
                {
                    _taskbarInitFailed = true;
                    return null;
                }
            }

            return _taskbarList;
        }

        public static bool IsMinimized(IntPtr hwnd) => hwnd != IntPtr.Zero && IsIconic(hwnd);

        public static bool IsForeground(IntPtr hwnd) => hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd && !IsIconic(hwnd);

        public static void TriggerFrameChanged(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            catch { }
        }

        public static void SetImmersiveDarkMode(IntPtr hwnd, bool isDark, bool overrideSystemBorder = false)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                int value = isDark ? 1 : 0;
                int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int));
                if (hr != 0)
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
                }

                // На Windows 11 дополнительно задаём цвет рамки при ручном переопределении темы (COLORREF: 0x00BBGGRR)
                if (IsWindows11OrGreater)
                {
                    int borderColor = overrideSystemBorder
                        ? (isDark ? 0x00403C3A : 0x00CCCCCC)
                        : DWMWA_COLOR_DEFAULT;
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
                }

                TriggerFrameChanged(hwnd);
            }
            catch { }
        }

        public static void FlashIfInactive(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || IsForeground(hwnd))
                return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
                uCount = uint.MaxValue,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }

        public static void StopFlash(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            var info = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hwnd,
                dwFlags = FLASHW_STOP,
                uCount = 0,
                dwTimeout = 0
            };
            FlashWindowEx(ref info);
        }

        public static void SetProgress(IntPtr hwnd, TaskbarProgressState state, double progressFraction)
        {
            if (hwnd == IntPtr.Zero)
                return;

            var tb = GetTaskbarList();
            if (tb == null)
                return;

            double clamped = Math.Clamp(progressFraction, 0.0, 1.0);
            try
            {
                tb.SetProgressState(hwnd, (int)state);
                if (state == TaskbarProgressState.Normal ||
                    state == TaskbarProgressState.Paused ||
                    state == TaskbarProgressState.Error)
                {
                    ulong completed = (ulong)Math.Round(clamped * 1000.0);
                    tb.SetProgressValue(hwnd, completed, 1000UL);
                }
            }
            catch { }
        }

        public static void ClearProgress(IntPtr hwnd)
        {
            SetProgress(hwnd, TaskbarProgressState.None, 0.0);
        }
    }

    /// <summary>
    /// Устраняет 1-пиксельную светлую полоску в верхней границе окна WinUI 3 на Windows 10
    /// при ExtendsContentIntoTitleBar = true: убирает 1px неклиентский отступ сверху в WM_NCCALCSIZE
    /// (когда окно не развёрнуто) и сохраняет изменение размера по верхнему краю в WM_NCHITTEST.
    /// </summary>
    public sealed class Win10TopBorderFix : IDisposable
    {
        private const uint WM_NCDESTROY = 0x0082;
        private const uint WM_NCCALCSIZE = 0x0083;
        private const uint WM_NCHITTEST = 0x0084;

        private const int HTCLIENT = 1;
        private const int HTCAPTION = 2;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;

        private static readonly UIntPtr SubclassId = new UIntPtr(0x4B505301);

        private delegate IntPtr SubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveWindowSubclass(
            IntPtr hWnd,
            SubclassProc pfnSubclass,
            UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        private readonly IntPtr _hwnd;
        private readonly SubclassProc _proc;
        private bool _attached;

        private Win10TopBorderFix(IntPtr hwnd)
        {
            _hwnd = hwnd;
            _proc = WndProc;
            if (SetWindowSubclass(_hwnd, _proc, SubclassId, UIntPtr.Zero))
            {
                _attached = true;
                TaskbarHelper.TriggerFrameChanged(_hwnd);
            }
        }

        public static Win10TopBorderFix AttachIfNeeded(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || TaskbarHelper.IsWindows11OrGreater)
                return null;

            try
            {
                return new Win10TopBorderFix(hwnd);
            }
            catch
            {
                return null;
            }
        }

        private IntPtr WndProc(
            IntPtr hWnd,
            uint uMsg,
            IntPtr wParam,
            IntPtr lParam,
            UIntPtr uIdSubclass,
            UIntPtr dwRefData)
        {
            if (uMsg == WM_NCDESTROY)
            {
                IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                Dispose();
                return res;
            }

            if (uMsg == WM_NCCALCSIZE && wParam != IntPtr.Zero && lParam != IntPtr.Zero)
            {
                // Поле rgrc[0].top структуры NCCALCSIZE_PARAMS располагается по смещению 4 байта
                int originalTop = Marshal.ReadInt32(lParam, 4);
                IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);

                if (!IsZoomed(hWnd))
                {
                    int calculatedTop = Marshal.ReadInt32(lParam, 4);
                    int delta = calculatedTop - originalTop;
                    if (delta > 0 && delta <= 4)
                    {
                        Marshal.WriteInt32(lParam, 4, originalTop);
                    }
                }

                return res;
            }

            if (uMsg == WM_NCHITTEST && !IsZoomed(hWnd))
            {
                IntPtr hit = DefSubclassProc(hWnd, uMsg, wParam, lParam);
                int hitCode = hit.ToInt32();

                if ((hitCode == HTCLIENT || hitCode == HTCAPTION) && GetWindowRect(hWnd, out RECT wr))
                {
                    long lp = lParam.ToInt64();
                    int x = unchecked((short)(lp & 0xFFFF));
                    int y = unchecked((short)((lp >> 16) & 0xFFFF));

                    uint dpi = GetDpiForWindow(hWnd);
                    if (dpi == 0) dpi = 96;
                    int topGrip = Math.Max(4, (int)Math.Round(5.0 * dpi / 96.0));
                    int cornerGrip = Math.Max(12, (int)Math.Round(16.0 * dpi / 96.0));

                    if (y >= wr.Top && y < wr.Top + topGrip)
                    {
                        if (x < wr.Left + cornerGrip)
                            return new IntPtr(HTTOPLEFT);
                        if (x >= wr.Right - cornerGrip)
                            return new IntPtr(HTTOPRIGHT);
                        return new IntPtr(HTTOP);
                    }
                }

                return hit;
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        public void Dispose()
        {
            if (!_attached)
                return;

            _attached = false;
            try
            {
                RemoveWindowSubclass(_hwnd, _proc, SubclassId);
            }
            catch { }
        }
    }
}
