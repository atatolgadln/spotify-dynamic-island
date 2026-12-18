using System.Windows;
using System.Windows.Interop;

namespace SpotifyDynamicIsland.Services;

public static class WindowInterop
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    public const int WM_HOTKEY = 0x0312;
    public const int HotkeyToggleId = 0x5344; // 'SD'
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_D = 0x44;

    public static bool RegisterToggleHotkey(Window window)
    {
        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0) return false;
        return RegisterHotKey(hWnd, HotkeyToggleId, MOD_ALT | MOD_NOREPEAT, VK_D);
    }

    public static void UnregisterToggleHotkey(Window window)
    {
        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd != 0)
        {
            UnregisterHotKey(hWnd, HotkeyToggleId);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    public static void ApplyNoActivateToolWindow(Window window)
    {
        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0)
        {
            return;
        }

        nint exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtr(hWnd, GWL_EXSTYLE, exStyle);
    }

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_TOPMOST = new(-1);

    /// <summary>
    /// Moves the window directly in physical screen pixels to the horizontal top-center
    /// of the selected monitor using SetWindowPos, avoiding WPF per-monitor DPI drift.
    /// </summary>
    public static bool PositionWindowTopCenter(Window window, int monitorIndex, double logicalWidthDip)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (screens.Length == 0)
        {
            return false;
        }

        int index = System.Math.Clamp(monitorIndex, 0, screens.Length - 1);
        var screen = screens[index];
        var workArea = screen.WorkingArea;

        nint hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0)
        {
            return false;
        }

        double scaleX = GetMonitorDpiScaleX(screen, window);
        int windowWidthPx = (int)System.Math.Round(logicalWidthDip * scaleX);
        int xPx = workArea.Left + (workArea.Width - windowWidthPx) / 2;
        int yPx = workArea.Top;

        return SetWindowPos(hWnd, HWND_TOPMOST, xPx, yPx, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private static double GetMonitorDpiScaleX(System.Windows.Forms.Screen screen, Window window)
    {
        try
        {
            var pt = new POINT { X = screen.WorkingArea.Left + 1, Y = screen.WorkingArea.Top + 1 };
            nint hMonitor = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (hMonitor != 0 && GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX / 96.0;
            }
        }
        catch
        {
            // Fall back to WPF DPI below.
        }

        if (window is not null)
        {
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
            if (dpi.DpiScaleX > 0)
            {
                return dpi.DpiScaleX;
            }
        }

        return 1.0;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static Rect GetMonitorWorkArea(int monitorIndex, Window window)
    {
        using var screen = new ScreenInfo(monitorIndex);
        return screen.WorkArea(window);
    }

    private static nint GetWindowLongPtr(nint hWnd, int nIndex)
    {
        if (Environment.Is64BitProcess)
        {
            return GetWindowLongPtr64(hWnd, nIndex);
        }

        return GetWindowLong32(hWnd, nIndex);
    }

    private static void SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong)
    {
        if (Environment.Is64BitProcess)
        {
            SetWindowLongPtr64(hWnd, nIndex, dwNewLong);
        }
        else
        {
            SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32());
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    private sealed class ScreenInfo : IDisposable
    {
        private readonly bool _valid;
        private readonly System.Drawing.Rectangle _workArea;

        public ScreenInfo(int monitorIndex)
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0)
            {
                _valid = false;
                _workArea = System.Drawing.Rectangle.Empty;
                return;
            }

            int index = System.Math.Clamp(monitorIndex, 0, screens.Length - 1);
            var screen = screens[index];
            _valid = true;
            _workArea = screen.WorkingArea;
        }

        public Rect WorkArea(Window window)
        {
            if (!_valid)
            {
                return window is not null && window.ActualWidth > 0
                    ? new Rect(0, 0, window.ActualWidth, window.ActualHeight)
                    : Rect.Empty;
            }

            double dpiX = 1.0;
            double dpiY = 1.0;

            if (window is not null)
            {
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
                dpiX = dpi.DpiScaleX;
                dpiY = dpi.DpiScaleY;
            }

            return new Rect(
                _workArea.Left / dpiX,
                _workArea.Top / dpiY,
                _workArea.Width / dpiX,
                _workArea.Height / dpiY);
        }

        public void Dispose()
        {
        }
    }
}
