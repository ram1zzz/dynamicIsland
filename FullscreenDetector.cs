using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DynamicIsland;

// Определяет, развёрнуто ли активное окно на весь экран (видео, игра, презентация)
public static class FullscreenDetector
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MONITOR_DEFAULTTONULL = 0;

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

    // Окна рабочего стола: они тоже «на весь экран», но это не полноэкранное приложение
    private static readonly string[] ShellClasses = { "Progman", "WorkerW", "Shell_TrayWnd" };

    // ownWindow — окно островка: проверяем только тот монитор, на котором он стоит
    public static bool IsForegroundFullscreen(IntPtr ownWindow)
    {
        if (ownWindow == IntPtr.Zero) return false;

        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            fg = GetAncestor(fg, 2 /* GA_ROOT */);
            if (fg == ownWindow) return false;

            var cls = new StringBuilder(64);
            GetClassName(fg, cls, cls.Capacity);
            if (Array.IndexOf(ShellClasses, cls.ToString()) >= 0) return false;

            // Полноэкранное окно на другом мониторе островку не мешает
            IntPtr monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONULL);
            if (monitor == IntPtr.Zero || monitor != MonitorFromWindow(ownWindow, MONITOR_DEFAULTTONULL))
                return false;

            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info) || !GetWindowRect(fg, out var r)) return false;

            // Окно закрывает весь монитор, включая панель задач.
            // Обычное развёрнутое окно занимает только рабочую область, поэтому сюда не попадает
            var m = info.rcMonitor;
            return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
        }
        catch
        {
            return false;
        }
    }
}
