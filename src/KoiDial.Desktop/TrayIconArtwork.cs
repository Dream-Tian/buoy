using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace KoiDial;

/// <summary>对应 assets/KoiDialTemplate.svg 的单色锦鲤。额斑镂空，Windows 另加深色轮廓。</summary>
internal static class TrayIconArtwork
{
    public const int Size = 32;

    public static WindowIcon CreateWindowIcon() => new(Render());

    public static RenderTargetBitmap Render()
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(Size, Size), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext();
        var fish = StreamGeometry.Parse("""
            M19.5 4C24.2 4.9 27.4 7.3 27.8 11.5C28.2 16.1 24.5 15.3 21.9 13.3
            C20 11.8 18.1 13.8 14.6 12.2Q13.9 11.9 14.6 11.5L16.8 9.9
            C11.2 9 5.5 13.1 5.5 18.7C5.5 22.1 7.2 23.5 10.7 24.1
            C13.1 24.5 15.1 25.6 16.2 27.7Q16.5 28.4 15.7 28.2L11.3 27.3
            L12.3 30.1Q12.6 30.9 11.8 30.6C6.5 28.8 1.9 23.9 1.9 17.6
            C1.9 10.9 6.4 5.3 13.3 3.9L11.8 2.3Q11.3 1.8 12 1.6Q16 .4 19.5 4Z
            M25 10A2.05 2.05 0 1 0 20.9 10A2.05 2.05 0 1 0 25 10Z
            """);
        var ticks = StreamGeometry.Parse("M26.4 18.15H29.25 M24.9 22.4L27.65 23.55 M21.8 25.7L23.75 27.95");
        if (OperatingSystem.IsWindows())
        {
            context.DrawGeometry(null, new Pen(Brushes.Black, 1.8, lineJoin: PenLineJoin.Round), fish);
            context.DrawGeometry(null, new Pen(Brushes.Black, 4.7, lineCap: PenLineCap.Round), ticks);
        }
        context.DrawGeometry(Brushes.White, null, fish);
        context.DrawGeometry(null, new Pen(Brushes.White, 2.9, lineCap: PenLineCap.Round), ticks);
        return bitmap;
    }
}
