using Avalonia.Controls;
using Avalonia.Media;

namespace KoiDial.Controls;

/// <summary>
/// Windows 上的无边框窗口需要自行标出四条边和四个角的命中区，系统才会在鼠标悬停时
/// 显示缩放光标、拖动时缩放窗口。其他平台不需要这层，保持隐藏。
/// </summary>
public sealed class WindowResizeZones : Grid
{
    public WindowResizeZones()
    {
        ColumnDefinitions = new ColumnDefinitions("6,*,6");
        RowDefinitions = new RowDefinitions("6,*,6");
        IsVisible = OperatingSystem.IsWindows();

        AddZone(0, 0, Win32Properties.Win32HitTestValue.TopLeft);
        AddZone(0, 1, Win32Properties.Win32HitTestValue.Top);
        AddZone(0, 2, Win32Properties.Win32HitTestValue.TopRight);
        AddZone(1, 0, Win32Properties.Win32HitTestValue.Left);
        AddZone(1, 2, Win32Properties.Win32HitTestValue.Right);
        AddZone(2, 0, Win32Properties.Win32HitTestValue.BottomLeft);
        AddZone(2, 1, Win32Properties.Win32HitTestValue.Bottom);
        AddZone(2, 2, Win32Properties.Win32HitTestValue.BottomRight);
    }

    private void AddZone(int row, int column, Win32Properties.Win32HitTestValue hitTest)
    {
        var zone = new Border { Background = Brushes.Transparent };
        SetRow(zone, row);
        SetColumn(zone, column);
        Win32Properties.SetNonClientHitTestResult(zone, hitTest);
        Children.Add(zone);
    }
}
