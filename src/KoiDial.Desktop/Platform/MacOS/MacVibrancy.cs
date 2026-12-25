using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace KoiDial.Platform.MacOS;

/// <summary>
/// 给无边框窗口垫一层系统材质。
/// macOS 26 起用 AppKit 的 NSGlassEffectView（Liquid Glass）：把它设为窗口的 contentView，
/// 再把 Avalonia 原来的渲染视图放进它的 contentView，窗口尺寸 / 圆角都由玻璃视图自己管。
/// 更老的 macOS 仍退回 NSVisualEffectView，行为不变。
/// Avalonia 自带的 TransparencyLevelHint=Blur 在没有标题栏的窗口上会退回 Transparent，
/// 所以这里直接通过 objc_msgSend 插原生视图。
/// </summary>
internal static class MacVibrancy
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    // NSVisualEffectMaterialPopover：浮层用的材质，跟随浅色 / 深色自动变。
    private const long MaterialPopover = 6;

    // NSVisualEffectBlendingModeBehindWindow：模糊窗口背后的内容。
    private const long BlendingBehindWindow = 0;

    // NSVisualEffectStateActive：窗口失焦也保持材质，不会褪成死灰色。
    private const long StateActive = 1;

    // NSViewWidthSizable | NSViewHeightSizable
    private const long ResizeWithWindow = 2 | 16;

    // NSGlassEffectViewStyleClear = 1（NSGlassEffectView.h，macOS 26+）。
    // Dock 的观感更接近 clear：regular 默认偏磨砂、发白；窗口内的大块卡片仍有半透明底。
    private const long GlassStyleClear = 1;

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendPointer(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidWithPointer(IntPtr receiver, IntPtr selector, IntPtr value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendInteger(IntPtr receiver, IntPtr selector, long value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendDouble(IntPtr receiver, IntPtr selector, double value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendTwoDoubles(IntPtr receiver, IntPtr selector, double first, double second);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendSubview(IntPtr receiver, IntPtr selector, IntPtr view, long positioned, IntPtr relativeTo);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendBool(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC)]
    private static extern IntPtr objc_getClass(string name);

    // 每个窗口持有一个 alloc/init 引用。关闭时原生窗口句柄可能已失效，按托管窗口清理。
    // Content 为原来的 Avalonia 渲染视图，仅玻璃容器需要在关闭材质时还原它。
    private readonly record struct Material(IntPtr View, IntPtr Content);
    private static readonly Dictionary<Window, Material> Materials = [];

    private static void Track(Window window, IntPtr view, IntPtr content = default)
    {
        Materials.Add(window, new Material(view, content));
        window.Closed += ReleaseMaterial;
    }

    private static void ReleaseMaterial(object? sender, EventArgs args)
    {
        if (sender is not Window window || !Materials.Remove(window, out var material)) return;
        window.Closed -= ReleaseMaterial;
        SendVoid(material.View, sel_registerName("release"));
    }

    /// <summary>
    /// 按窗口尺寸铺一层系统材质，圆角跟外壳保持一致。重复调用不会叠加视图。
    /// 返回 false 表示没插进去（拿不到原生窗口），调用方应该退回纯色。
    /// </summary>
    public static bool Apply(Window window, double cornerRadius, bool interactive)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            var nsWindow = WindowOf(window);
            if (nsWindow == IntPtr.Zero)
            {
                return false;
            }

            if (OperatingSystem.IsMacOSVersionAtLeast(26) && ApplyGlass(nsWindow, window, cornerRadius, interactive))
            {
                return true;
            }

            return ApplyLegacy(nsWindow, window, cornerRadius);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // 原生调用不可用时保持纯色窗口，不影响主流程。
            return false;
        }
    }

    /// <summary>
    /// macOS 26+：NSGlassEffectView 必须是窗口的 contentView，Avalonia 的视图要放进它的
    /// contentView 才会在当前 glass 之上。直接把玻璃视图当兄弟塞进 themeFrame 会让
    /// Auto Layout 把窗口撑大，所以这里改成「玻璃容器 + 原 contentView」的结构。
    /// </summary>
    private static bool ApplyGlass(IntPtr nsWindow, Window window, double cornerRadius, bool interactive)
    {
        var content = SendPointer(nsWindow, sel_registerName("contentView"));
        if (content == IntPtr.Zero)
        {
            return false;
        }

        if (Materials.TryGetValue(window, out var existing))
        {
            if (existing.Content == IntPtr.Zero) return false;
            if (content == existing.View
                && SendPointer(existing.View, sel_registerName("contentView")) == existing.Content)
            {
                UpdateGlass(existing.View, cornerRadius, interactive);
                ForceActiveAppearance(nsWindow);
                return true;
            }

            // 视图层级被外面重置过：丢掉旧记录，下面按当前 contentView 重新装。
            ReleaseMaterial(window, EventArgs.Empty);
        }

        var glassClass = objc_getClass("NSGlassEffectView");
        if (glassClass == IntPtr.Zero)
        {
            return false;
        }

        var glass = SendPointer(SendPointer(glassClass, sel_registerName("alloc")), sel_registerName("init"));
        if (glass == IntPtr.Zero)
        {
            return false;
        }

        // 在挂入渲染视图前先对齐大小，切换材质时不用经历一次从零开始的布局。
        SendTwoDoubles(glass, sel_registerName("setFrameSize:"), window.ClientSize.Width, window.ClientSize.Height);
        SendInteger(glass, sel_registerName("setStyle:"), GlassStyleClear);
        UpdateGlass(glass, cornerRadius, interactive);
        SendBool(glass, sel_registerName("setClipsToBounds:"), true);

        // NSGlassEffectView 只保证 contentView 在玻璃里；先把 Avalonia 的视图挪进去，
        // 再把玻璃设为窗口的 contentView。NSWindow 会自动把二层都铺满内容区。
        SendVoidWithPointer(glass, sel_registerName("setContentView:"), content);
        SendVoidWithPointer(nsWindow, sel_registerName("setContentView:"), glass);

        ForceActiveAppearance(nsWindow);

        // 玻璃要透出桌面；Avalonia 的透明无边框窗口通常已经 setOpaque:NO + clear，
        // 这里再显式确认一遍，免得窗口自己的底色盖住玻璃。
        SendBool(nsWindow, sel_registerName("setOpaque:"), false);
        var clear = SendPointer(objc_getClass("NSColor"), sel_registerName("clearColor"));
        if (clear != IntPtr.Zero)
        {
            SendVoidWithPointer(nsWindow, sel_registerName("setBackgroundColor:"), clear);
        }

        Track(window, glass, content);
        return true;
    }

    private static void UpdateGlass(IntPtr glass, double cornerRadius, bool interactive)
    {
        SendDouble(glass, sel_registerName("setCornerRadius:"), cornerRadius);
        var selector = sel_registerName("setEffectIsInteractive:");
        if (RespondsTo(glass, selector))
        {
            SendBool(glass, selector, interactive);
        }
    }

    /// <summary>macOS 15 及更早：沿用 NSVisualEffectView 作为窗口背后的材质层。</summary>
    private static bool ApplyLegacy(IntPtr nsWindow, Window window, double cornerRadius)
    {
        var content = SendPointer(nsWindow, sel_registerName("contentView"));
        var host = SendPointer(content, sel_registerName("superview"));
        if (host == IntPtr.Zero)
        {
            return false;
        }

        IntPtr effect;
        if (Materials.TryGetValue(window, out var existing))
        {
            if (existing.Content != IntPtr.Zero) return false;
            effect = existing.View;
        }
        else
        {
            effect = CreateEffectView();
            if (effect == IntPtr.Zero)
            {
                return false;
            }

            SendInteger(effect, sel_registerName("setAutoresizingMask:"), ResizeWithWindow);
            // NSWindowBelow：垫在 Avalonia 的渲染视图下面。
            SendSubview(host, sel_registerName("addSubview:positioned:relativeTo:"), effect, -1, content);
            Track(window, effect);
        }

        SendTwoDoubles(effect, sel_registerName("setFrameOrigin:"), 0, 0);
        SendTwoDoubles(effect, sel_registerName("setFrameSize:"), window.Bounds.Width, window.Bounds.Height);
        ApplyCornerRadius(effect, cornerRadius);

        return true;
    }

    private static IntPtr CreateEffectView()
    {
        var effectClass = objc_getClass("NSVisualEffectView");
        if (effectClass == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var effect = SendPointer(SendPointer(effectClass, sel_registerName("alloc")), sel_registerName("init"));
        if (effect == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        SendInteger(effect, sel_registerName("setMaterial:"), MaterialPopover);
        SendInteger(effect, sel_registerName("setBlendingMode:"), BlendingBehindWindow);
        SendInteger(effect, sel_registerName("setState:"), StateActive);
        return effect;
    }

    private static void ApplyCornerRadius(IntPtr effect, double cornerRadius)
    {
        // NSVisualEffectView 自己没有 cornerRadius，只能靠 layer 裁。
        SendInteger(effect, sel_registerName("setWantsLayer:"), 1);
        var layer = SendPointer(effect, sel_registerName("layer"));
        if (layer != IntPtr.Zero)
        {
            SendDouble(layer, sel_registerName("setCornerRadius:"), cornerRadius);
            SendInteger(layer, sel_registerName("setMasksToBounds:"), 1);
        }
    }

    /// <summary>关掉材质时把原生材质层摘掉，窗口退回纯色。</summary>
    public static void Remove(Window window)
    {
        if (!OperatingSystem.IsMacOS() || !Materials.TryGetValue(window, out var material))
        {
            return;
        }

        try
        {
            var nsWindow = WindowOf(window);
            if (nsWindow == IntPtr.Zero)
            {
                return;
            }

            if (material.Content != IntPtr.Zero)
            {
                // 把 Avalonia 原来的渲染视图放回 window.contentView，玻璃容器随之退场。
                if (SendPointer(nsWindow, sel_registerName("contentView")) == material.View
                    && SendPointer(material.View, sel_registerName("contentView")) == material.Content)
                {
                    // 换父视图期间临时持有渲染视图，避免旧容器仍把它当作自己的 contentView。
                    SendPointer(material.Content, sel_registerName("retain"));
                    try
                    {
                        SendVoidWithPointer(material.View, sel_registerName("setContentView:"), IntPtr.Zero);
                        SendVoidWithPointer(nsWindow, sel_registerName("setContentView:"), material.Content);
                    }
                    finally
                    {
                        SendVoid(material.Content, sel_registerName("release"));
                    }
                }
            }
            else
            {
                SendVoid(material.View, sel_registerName("removeFromSuperview"));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        finally
        {
            ReleaseMaterial(window, EventArgs.Empty);
        }
    }

    internal static IntPtr WindowOf(Window window)
    {
        var handle = window.TryGetPlatformHandle();
        if (handle is null || handle.Handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var target = handle.Handle;
        if (RespondsTo(target, sel_registerName("contentView")))
        {
            return target;
        }

        // Avalonia 给的可能是个 NSView，往上取它所在的 NSWindow。
        var windowSelector = sel_registerName("window");
        return RespondsTo(target, windowSelector) ? SendPointer(target, windowSelector) : IntPtr.Zero;
    }

    private static bool RespondsTo(IntPtr target, IntPtr selector) =>
        SendBoolWithArg(target, sel_registerName("respondsToSelector:"), selector);

    /// <summary>
    /// NSGlassEffectView 没有 NSVisualEffectView.state 那种公开开关：窗口一旦不是 key window，
    /// AppKit 会把 clear 玻璃也切回磨砂灰。AppKit 私有的 _setForceMainAppearance: 能让窗口始终
    /// 按 active appearance 绘制；方法不存在时跳过（最坏只是回到系统的失焦磨砂效果）。
    /// </summary>
    private static void ForceActiveAppearance(IntPtr nsWindow)
    {
        var selector = sel_registerName("_setForceMainAppearance:");
        if (RespondsTo(nsWindow, selector))
        {
            SendBool(nsWindow, selector, true);
        }
    }

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SendBoolWithArg(IntPtr receiver, IntPtr selector, IntPtr argument);
}
