using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Buoy;

/// <summary>
/// 托盘图标的唯一画法：macOS 菜单栏和 Windows 托盘共用同一张浮标。
/// 白色填充加深色描边，深色、浅色任务栏都看得清。
/// </summary>
internal static class TrayIconArtwork
{
    public const int Size = 32;

    /// <summary>
    /// 生成给 Avalonia TrayIcon / 窗口用的图标。位图所有权交给 WindowIcon，调用方不要再释放。
    /// </summary>
    public static WindowIcon CreateWindowIcon() => new(Render());

    /// <summary>渲染成 32×32 的 BGRA 位图，Windows 托盘再用它转成 HICON。</summary>
    public static RenderTargetBitmap Render()
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(Size, Size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var ink = new SolidColorBrush(Colors.White);
            var outline = new Pen(new SolidColorBrush(Colors.Black), 1.1);
            context.DrawEllipse(ink, outline, new Point(16, 5.6), 3, 3);
            context.DrawRectangle(ink, outline, new Rect(14.6, 8, 2.8, 5.6), 1.4, 1.4);

            var body = StreamGeometry.Parse("M11.5,12.5 C11.5,10.6 20.5,10.6 20.5,12.5 L24.2,24 C25.2,27.6 21,29.6 16,29.6 C11,29.6 6.8,27.6 7.8,24 Z");
            var band = new RectangleGeometry(new Rect(6, 18, 20, 3));
            context.DrawGeometry(ink, outline, new CombinedGeometry(GeometryCombineMode.Exclude, body, band));
        }

        return bitmap;
    }
}