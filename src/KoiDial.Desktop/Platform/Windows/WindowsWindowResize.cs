using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace KoiDial.Platform.Windows;

/// <summary>
/// Avalonia 在 Windows 上会把无边框窗口的 WS_THICKFRAME 去掉，并且
/// Win32Properties.NonClientHitTestResult 只有在启用扩展客户区后才会被处理。
/// 这里直接补回可缩放样式并响应 WM_NCHITTEST，让四条边和四个角由系统完成
/// 悬停光标与拖动缩放，不依赖窗口内容层的透明覆盖物。
/// </summary>
internal static class WindowsWindowResize
{
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WS_THICKFRAME = 0x00040000;
    private const double GripDips = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    /// <summary>
    /// canResize 用来动态决定当前能否缩放：主窗口在迷你模式和最大化时不能拖边缩放，
    /// 设置与历史窗口则跟随自身 CanResize。其他平台不需要这层。
    /// </summary>
    public static void Attach(Window window, Func<bool>? canResize = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        bool CanResize() => canResize?.Invoke() ?? window.CanResize;

        Win32Properties.CustomWindowStylesCallback styles = (style, exStyle) =>
            CanResize() ? (style | WS_THICKFRAME, exStyle) : (style, exStyle);

        Win32Properties.CustomWndProcHookCallback hitTest =
            (IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != WM_NCHITTEST || !CanResize() || !window.IsVisible
                    || window.WindowState != WindowState.Normal
                    || !GetWindowRect(hWnd, out var bounds))
                {
                    return IntPtr.Zero;
                }

                var raw = lParam.ToInt64();
                var screenX = unchecked((short)(raw & 0xFFFF));
                var screenY = unchecked((short)((raw >> 16) & 0xFFFF));
                var dpi = GetDpiForWindow(hWnd);
                var grip = Math.Max(1, (int)Math.Round(GripDips * (dpi > 0 ? dpi : 96) / 96.0));
                var hit = WindowResizeHitTest.FromScreenPoint(screenX, screenY,
                    bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, grip);
                if (hit == WindowResizeHitTest.HitClient)
                {
                    return IntPtr.Zero;
                }

                handled = true;
                return (IntPtr)hit;
            };

        Win32Properties.AddWindowStylesCallback(window, styles);
        Win32Properties.AddWndProcHookCallback(window, hitTest);
        window.Closed += (_, _) =>
        {
            Win32Properties.RemoveWindowStylesCallback(window, styles);
            Win32Properties.RemoveWndProcHookCallback(window, hitTest);
        };
    }
}
