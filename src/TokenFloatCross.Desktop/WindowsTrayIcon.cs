using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Buoy;

/// <summary>
/// Windows 托盘：左键打开主窗口，右键弹出圆角菜单。
/// </summary>
internal static class WindowsTrayIcon
{
    private const int WmUser = 0x0400;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int NimAdd = 0;
    private const int NimModify = 1;
    private const int NimDelete = 2;
    private const int NifMessage = 0x1;
    private const int NifIcon = 0x2;
    private const int NifTip = 0x4;
    private const int Callback = WmUser + 20;
    private const int IdiApplication = 32512;
    private const uint BiRgb = 0;
    private const int MaxAddAttempts = 5;

    private static readonly WndProcDelegate Proc = WindowProc;

    /// <summary>
    /// 资源管理器重启后（崩溃恢复、更新、注销再登录）托盘里所有图标都会消失，
    /// 它会给每个窗口广播 TaskbarCreated，收到就得把自己重新加回去。
    /// </summary>
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    private static IntPtr _window;
    private static IntPtr _icon;
    private static bool _ownsIcon;
    private static NotifyIconData _data;

    public static void Install()
    {
        if (!OperatingSystem.IsWindows() || _window != IntPtr.Zero)
        {
            return;
        }

        var className = "BuoyTray";
        var windowClass = new WndClass
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc),
            lpszClassName = className
        };
        RegisterClass(ref windowClass);
        _window = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_window == IntPtr.Zero)
        {
            Log($"create tray window failed err={Marshal.GetLastWin32Error()}");
            return;
        }

        _icon = CreateIcon();
        _ownsIcon = _icon != IntPtr.Zero;
        if (!_ownsIcon)
        {
            // 图标渲染失败时至少让托盘里有个能点的图标，别整块消失。
            _icon = LoadIcon(IntPtr.Zero, (IntPtr)IdiApplication);
        }

        _data = new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = _window,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = Callback,
            hIcon = _icon,
            szTip = "Buoy"
        };
        Add(0);
    }

    /// <summary>
    /// 开机自启时资源管理器的托盘可能还没准备好，Shell_NotifyIcon 会直接失败；
    /// 这里隔一会儿重试几次，失败也不影响主窗口。
    /// </summary>
    private static void Add(int attempt)
    {
        // UpdateTip 会把 uFlags 改成只有 NifTip，重新注册前得还原成完整的图标标志。
        _data.uFlags = NifMessage | NifIcon | NifTip;
        if (Shell_NotifyIcon(NimAdd, ref _data))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        if (attempt + 1 >= MaxAddAttempts)
        {
            Log($"add tray icon gave up after {attempt + 1} attempts err={error}");
            return;
        }

        DispatcherTimer.RunOnce(() => Add(attempt + 1), TimeSpan.FromMilliseconds(500 * (attempt + 1)));
    }

    public static void UpdateTip(string text)
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        var tip = text.Length > 127 ? text[..127] : text;
        var data = _data;
        data.uFlags = NifTip;
        data.szTip = tip;
        if (!Shell_NotifyIcon(NimModify, ref data))
        {
            Log($"update tray tip failed err={Marshal.GetLastWin32Error()}");
        }

        // 记住最新文案，资源管理器重启后重新注册时带回去。
        _data.szTip = tip;
    }

    public static void Remove()
    {
        if (_window == IntPtr.Zero)
        {
            return;
        }

        Shell_NotifyIcon(NimDelete, ref _data);
        if (_ownsIcon && _icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
        }

        _icon = IntPtr.Zero;
        _ownsIcon = false;
        DestroyWindow(_window);
        _window = IntPtr.Zero;
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (TaskbarCreated != 0 && msg == TaskbarCreated)
        {
            // 新的资源管理器不认旧的注册记录，重新 NIM_ADD 一次即可。
            Add(0);
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        if (msg == Callback)
        {
            var mouse = lParam.ToInt32() & 0xFFFF;
            if (mouse == WmLButtonUp)
            {
                App.ShowMain();
            }
            else if (mouse == WmRButtonUp)
            {
                App.ShowTrayMenu();
            }
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 托盘图标起不来（多半是资源管理器状态异常）时留一份记录，
    /// 正常启动不写文件，免得每次开机都往磁盘上添日志。
    /// </summary>
    private static void Log(string text)
    {
        Trace.WriteLine($"Buoy tray: {text}");
        try
        {
            var folder = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Buoy");
            System.IO.Directory.CreateDirectory(folder);
            var file = System.IO.Path.Combine(folder, "tray.log");
            var info = new System.IO.FileInfo(file);
            if (info.Exists && info.Length > 32 * 1024)
            {
                System.IO.File.Delete(file);
            }

            System.IO.File.AppendAllText(file, $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 记日志失败不值得影响托盘本身。
        }
    }

    private static IntPtr CreateIcon()
    {
        try
        {
            return CreateIconCore();
        }
        catch (Exception error)
        {
            // 图标画不出来不值得让整个托盘安装失败；退回系统默认图标。
            Log($"render icon failed: {error.GetType().Name}: {error.Message}");
            return IntPtr.Zero;
        }
    }

    private static IntPtr CreateIconCore()
    {
        const int size = TrayIconArtwork.Size;
        using var source = TrayIconArtwork.Render();
        using var pixels = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        var header = new BitmapInfoHeader
        {
            biSize = Marshal.SizeOf<BitmapInfoHeader>(),
            biWidth = size,
            biHeight = -size,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BiRgb
        };
        var color = CreateDIBSection(IntPtr.Zero, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteObject(color);
            return IntPtr.Zero;
        }

        using (var buffer = pixels.Lock())
        {
            source.CopyPixels(buffer, AlphaFormat.Unpremul);
            for (var y = 0; y < size; y++)
            {
                CopyMemory(
                    IntPtr.Add(bits, y * size * 4),
                    IntPtr.Add(buffer.Address, y * buffer.RowBytes),
                    (UIntPtr)(size * 4));
            }
        }

        // 32 位图标的透明像素由 alpha 决定，AND mask 全填 0 即可；不填的话 CreateBitmap
        // 留下的是未初始化内存，偶尔会把边缘随机抠掉。
        var maskStride = ((size + 15) / 16) * 2;
        var maskBits = new byte[maskStride * size];
        var maskHandle = GCHandle.Alloc(maskBits, GCHandleType.Pinned);
        var mask = CreateBitmap(size, size, 1, 1, maskHandle.AddrOfPinnedObject());
        maskHandle.Free();

        var info = new IconInfo { fIcon = true, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClass(ref WndClass lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr iconName);

    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    private static extern void CopyMemory(IntPtr destination, IntPtr source, UIntPtr count);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, IntPtr bits);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo icon);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);
}
