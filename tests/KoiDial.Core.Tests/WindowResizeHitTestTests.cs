using KoiDial.Platform.Windows;

namespace KoiDial.Core.Tests;

public sealed class WindowResizeHitTestTests
{
    private const int Left = 100;
    private const int Top = 200;
    private const int Right = 660;
    private const int Bottom = 670;
    private const int Grip = 6;

    [Theory]
    [InlineData(380, 435, 0)] // 中间内容区交给 Avalonia 处理
    [InlineData(106, 435, WindowResizeHitTest.HitClient)] // 刚好越过左边缘的 6 DIP 命中区
    [InlineData(105, 435, WindowResizeHitTest.HitLeft)]
    [InlineData(654, 435, WindowResizeHitTest.HitRight)]
    [InlineData(653, 435, WindowResizeHitTest.HitClient)]
    [InlineData(380, 205, WindowResizeHitTest.HitTop)]
    [InlineData(380, 664, WindowResizeHitTest.HitBottom)]
    public void Edge_strips_map_to_native_resize_codes(int x, int y, int expected)
    {
        Assert.Equal(expected, WindowResizeHitTest.FromScreenPoint(x, y, Left, Top, Right, Bottom, Grip));
    }

    [Theory]
    [InlineData(100, 200, WindowResizeHitTest.HitTopLeft)]
    [InlineData(659, 200, WindowResizeHitTest.HitTopRight)]
    [InlineData(100, 669, WindowResizeHitTest.HitBottomLeft)]
    [InlineData(659, 669, WindowResizeHitTest.HitBottomRight)]
    public void Four_corners_prefer_diagonal_resize(int x, int y, int expected)
    {
        Assert.Equal(expected, WindowResizeHitTest.FromScreenPoint(x, y, Left, Top, Right, Bottom, Grip));
    }

    [Theory]
    [InlineData(99, 300)]
    [InlineData(660, 300)]
    [InlineData(300, 199)]
    [InlineData(300, 670)]
    public void Points_outside_window_are_not_claimed(int x, int y)
    {
        Assert.Equal(WindowResizeHitTest.HitClient,
            WindowResizeHitTest.FromScreenPoint(x, y, Left, Top, Right, Bottom, Grip));
    }

    [Fact]
    public void Negative_monitor_coordinates_keep_the_same_edge_mapping()
    {
        // 副屏在主屏左侧时，Win32 的屏幕坐标是负数，lParam 高/低字需要按有符号 short 还原。
        Assert.Equal(WindowResizeHitTest.HitBottomRight,
            WindowResizeHitTest.FromScreenPoint(-1361, 1079, -1920, 0, -1920 + 560, 1080, Grip));
        Assert.Equal(WindowResizeHitTest.HitClient,
            WindowResizeHitTest.FromScreenPoint(-1600, 500, -1920, 0, -1920 + 560, 1080, Grip));
    }
}
