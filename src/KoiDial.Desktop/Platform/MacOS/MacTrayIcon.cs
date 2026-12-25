using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace KoiDial.Platform.MacOS;

/// <summary>
/// macOS 菜单栏图标。Avalonia 11.3 的 TrayIcon 在 macOS 上不触发 Clicked，
/// 只能弹原生菜单；这里直接使用 NSStatusItem，让单击图标就能打开用量面板。
/// 图标图片仍由 <see cref="TrayIconArtwork"/> 生成，和 Windows 托盘保持同一只锦鲤。
/// </summary>
internal static class MacTrayIcon
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string TargetClassName = "KoiDialTrayTarget";

    // NSSquareStatusItemLength = -1.0；左键抬起与右键抬起。
    private const double SquareStatusItemLength = -1.0;
    private const ulong LeftOrRightMouseUp = (1UL << 2) | (1UL << 4);

    private static IntPtr _statusItem;
    private static IntPtr _button;
    private static IntPtr _target;
    private static bool _installed;

    // 委托必须一直存活，OC 的 target/action 只保存函数指针。
    private static readonly TrayAction TrayActionCallback = OnTrayClicked;

    public static bool IsInstalled => _installed;

    public static bool TryInstall()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        if (_installed)
        {
            return true;
        }

        try
        {
            var targetClass = RegisterTargetClass();
            var target = SendPointer(SendPointer(targetClass, Selector("alloc")), Selector("init"));
            var statusBar = SendPointer(Class("NSStatusBar"), Selector("systemStatusBar"));
            var statusItem = SendPointerDouble(
                statusBar, Selector("statusItemWithLength:"), SquareStatusItemLength);
            if (target == IntPtr.Zero || statusItem == IntPtr.Zero)
            {
                return false;
            }

            // Avalonia 自己的实现会 retain NSStatusItem；这里跨托管调用持有，同样自己 retain。
            SendPointer(statusItem, Selector("retain"));
            var button = SendPointer(statusItem, Selector("button"));
            if (button == IntPtr.Zero)
            {
                return false;
            }

            using var png = new MemoryStream();
            using (var rendered = TrayIconArtwork.Render())
            {
                rendered.Save(png);
            }

            var image = CreateImage(png.ToArray());
            if (image != IntPtr.Zero)
            {
                SendVoidSize(image, Selector("setSize:"), new CGSize(18, 18));
                SendVoidBool(image, Selector("setTemplate:"), true);
                SendVoidPointer(button, Selector("setImage:"), image);
            }

            SendVoidPointer(button, Selector("setTarget:"), target);
            SendVoidPointer(button, Selector("setAction:"), Selector("trayClicked:"));
            // 右键也打开同一个用量面板；菜单栏弹层不区分左右键。
            SendUnsignedLong(button, Selector("sendActionOn:"), LeftOrRightMouseUp);

            _statusItem = statusItem;
            _button = button;
            _target = target;
            _installed = true;
            return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
        {
            Trace.WriteLine($"KoiDial macOS tray unavailable: {exception.Message}");
            return false;
        }
    }

    public static void SetHighlighted(bool highlighted)
    {
        if (!_installed || _button == IntPtr.Zero)
        {
            return;
        }

        try
        {
            SendVoidBool(_button, Selector("setHighlighted:"), highlighted);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 高亮只是视觉状态，失败不影响菜单栏图标本身。
        }
    }

    public static void Remove()
    {
        if (!_installed)
        {
            return;
        }

        try
        {
            var statusBar = SendPointer(Class("NSStatusBar"), Selector("systemStatusBar"));
            if (statusBar != IntPtr.Zero && _statusItem != IntPtr.Zero)
            {
                SendVoidPointer(statusBar, Selector("removeStatusItem:"), _statusItem);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        _installed = false;
        _statusItem = _button = _target = IntPtr.Zero;
    }

    private static IntPtr RegisterTargetClass()
    {
        var existing = objc_getClass(TargetClassName);
        if (existing != IntPtr.Zero)
        {
            return existing;
        }

        var targetClass = objc_allocateClassPair(Class("NSObject"), TargetClassName, 0);
        if (targetClass == IntPtr.Zero)
        {
            throw new EntryPointNotFoundException("objc_allocateClassPair returned null");
        }

        var callback = Marshal.GetFunctionPointerForDelegate(TrayActionCallback);
        if (!class_addMethod(targetClass, Selector("trayClicked:"), callback, "v@:@"))
        {
            throw new EntryPointNotFoundException("class_addMethod failed for trayClicked:");
        }

        objc_registerClassPair(targetClass);
        return targetClass;
    }

    private static IntPtr CreateImage(byte[] png)
    {
        var dataClass = Class("NSData");
        var bytes = GCHandle.Alloc(png, GCHandleType.Pinned);
        IntPtr data;
        try
        {
            data = SendPointerBytes(
                dataClass, Selector("dataWithBytes:length:"), bytes.AddrOfPinnedObject(), (nuint)png.Length);
        }
        finally
        {
            bytes.Free();
        }

        if (data == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var imageClass = Class("NSImage");
        return SendPointerPointer(
            SendPointer(imageClass, Selector("alloc")), Selector("initWithData:"), data);
    }

    private static void OnTrayClicked(IntPtr self, IntPtr command, IntPtr sender)
    {
        try
        {
            // 不直接在 Cocoa 的 action 里切换窗口焦点，先让本次点击完整结束。
            Dispatcher.UIThread.Post(App.ShowTrayMenu, DispatcherPriority.Input);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"KoiDial macOS tray click failed: {exception.Message}");
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TrayAction(IntPtr self, IntPtr command, IntPtr sender);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGSize
    {
        public readonly double Width;
        public readonly double Height;

        public CGSize(double width, double height)
        {
            Width = width;
            Height = height;
        }
    }

    private static IntPtr Class(string name) => objc_getClass(name);
    private static IntPtr Selector(string name) => sel_registerName(name);

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC)]
    private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nuint extraBytes);

    [DllImport(ObjC)]
    private static extern void objc_registerClassPair(IntPtr targetClass);

    [DllImport(ObjC)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool class_addMethod(IntPtr targetClass, IntPtr name, IntPtr implementation, string types);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointerDouble(IntPtr receiver, IntPtr selector, double value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointerPointer(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointerBytes(IntPtr receiver, IntPtr selector, IntPtr bytes, nuint length);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidPointer(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidSize(IntPtr receiver, IntPtr selector, CGSize size);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendUnsignedLong(IntPtr receiver, IntPtr selector, ulong value);
}
