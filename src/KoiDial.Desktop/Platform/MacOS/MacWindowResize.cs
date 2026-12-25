using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace KoiDial.Platform.MacOS;

/// <summary>
/// Avalonia 11.3.4 的 macOS 后端只在 SystemDecorations.Full 时设置
/// NSWindowStyleMaskResizable；无边框窗口需要在这里补上原生可缩放标志。
/// </summary>
internal static class MacWindowResize
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const nuint Resizable = 1 << 3; // NSWindowStyleMaskResizable

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nuint SendUInt(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendUIntWithUInt(IntPtr receiver, IntPtr selector, nuint value);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    /// <summary>
    /// 给无边框窗口挂上原生边缘缩放：显示后延后一拍补回可缩放样式，否则 Avalonia 的
    /// Show → UpdateAppearance 会把它清掉；之后每次尺寸变化再补一次。
    /// canResize 用来动态决定当前能否缩放（比如主窗口的迷你模式）。
    /// </summary>
    public static void Attach(Window window, Func<bool>? canResize = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        void Apply() => SetResizable(window, canResize?.Invoke() ?? window.CanResize);

        window.Opened += (_, _) => Dispatcher.UIThread.Post(Apply);
        window.Resized += (_, _) => Apply();
    }

    public static void SetResizable(Window window, bool resizable)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var nsWindow = MacVibrancy.WindowOf(window);
            if (nsWindow == IntPtr.Zero)
            {
                return;
            }

            var style = SendUInt(nsWindow, sel_registerName("styleMask"));
            var updated = resizable ? style | Resizable : style & ~Resizable;
            if (updated != style)
            {
                SendUIntWithUInt(nsWindow, sel_registerName("setStyleMask:"), updated);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 原生调用不可用时仍保留 Avalonia 自己的缩放路径。
        }
    }
}
