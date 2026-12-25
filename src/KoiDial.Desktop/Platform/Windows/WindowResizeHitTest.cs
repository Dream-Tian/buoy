namespace KoiDial.Platform.Windows;

/// <summary>
/// 把屏幕坐标映射为 Win32 非客户区的缩放命中值。独立成纯计算，便于在不同 DPI 和
/// 多显示器负坐标下做回归测试；系统只会在窗口外框内询问命中结果。
/// </summary>
internal static class WindowResizeHitTest
{
    public const int HitClient = 0;
    public const int HitLeft = 10;
    public const int HitRight = 11;
    public const int HitTop = 12;
    public const int HitTopLeft = 13;
    public const int HitTopRight = 14;
    public const int HitBottom = 15;
    public const int HitBottomLeft = 16;
    public const int HitBottomRight = 17;

    public static int FromScreenPoint(int screenX, int screenY,
        int left, int top, int right, int bottom, int grip)
    {
        if (right <= left || bottom <= top || grip <= 0
            || screenX < left || screenX >= right || screenY < top || screenY >= bottom)
        {
            return HitClient;
        }

        var x = screenX - left;
        var y = screenY - top;
        var width = right - left;
        var height = bottom - top;
        var atLeft = x < grip;
        var atRight = x >= width - grip;
        var atTop = y < grip;
        var atBottom = y >= height - grip;

        if (atTop)
        {
            return atLeft ? HitTopLeft : atRight ? HitTopRight : HitTop;
        }

        if (atBottom)
        {
            return atLeft ? HitBottomLeft : atRight ? HitBottomRight : HitBottom;
        }

        return atLeft ? HitLeft : atRight ? HitRight : HitClient;
    }
}
