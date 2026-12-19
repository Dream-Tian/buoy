using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;

namespace KoiDial;

public partial class TrayMenuWindow : Window
{
    public TrayMenuWindow()
    {
        InitializeComponent();
        Opened += (_, _) => App.ApplyWindowVibrancy(this, 9);
        Closed += (_, _) => MacVibrancy.Remove(this);
        Deactivated += (_, _) => Close();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                Close();
            }
        };
    }

    public void OpenAtCursor()
    {
        var primary = Screens.Primary;
        var cursor = OperatingSystem.IsWindows() && TryGetCursor(out var point)
            ? new PixelPoint(point.X, point.Y)
            : new PixelPoint(
                (primary?.WorkingArea.Right ?? 1920) - 120,
                (primary?.WorkingArea.Bottom ?? 1080) - 40);
        var screen = Screens.ScreenFromPoint(cursor) ?? primary;

        // 按布局估算先摆一次，Show 之后再拿实际尺寸校正。估算值 = 五个 24 高按钮 +
        // 4,4 内边距 + 1px 边框 + 一条分隔线；只用于避免第一帧落在屏幕外。
        var scaling = screen?.Scaling ?? 1;
        Position = Place(cursor, Scale(new Size(Width, 137), scaling), screen);
        Show();
        UpdateLayout();
        Position = Place(cursor, Scale(ClientSize, scaling), screen);
        Activate();
    }

    private static PixelSize Scale(Size size, double scaling) =>
        new((int)Math.Ceiling(size.Width * scaling), (int)Math.Ceiling(size.Height * scaling));

    /// <summary>
    /// 菜单贴着托盘图标弹，默认放在光标上方；上方放不下（顶部任务栏）时改放下方，
    /// 左右也夹在工作区内，避免多屏或高 DPI 下露出屏幕。
    /// </summary>
    private static PixelPoint Place(PixelPoint cursor, PixelSize size, Screen? screen)
    {
        if (screen is null)
        {
            return new PixelPoint(cursor.X - size.Width + 8, cursor.Y - size.Height - 8);
        }

        var area = screen.WorkingArea;
        var x = cursor.X - size.Width / 2;
        var y = cursor.Y - size.Height - 8;
        if (y < area.Y + 4)
        {
            y = cursor.Y + 8;
        }

        x = Math.Clamp(x, area.X + 4, Math.Max(area.X + 4, area.Right - size.Width - 4));
        y = Math.Clamp(y, area.Y + 4, Math.Max(area.Y + 4, area.Bottom - size.Height - 4));
        return new PixelPoint(x, y);
    }

    private void ShowButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        App.ShowMain();
    }

    private void SettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        App.ShowSettings();
    }

    private void HistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        App.ShowHistory();
    }

    private void RefreshButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        App.RefreshFromMenu();
    }

    private void ExitButton_Click(object? sender, RoutedEventArgs e)
    {
        Close();
        App.IsExiting = true;
        if (Application.Current?.ApplicationLifetime is ClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    private static bool TryGetCursor(out CursorPoint point)
    {
        point = default;
        return GetCursorPos(out point);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    private struct CursorPoint
    {
        public int X;
        public int Y;
    }
}
