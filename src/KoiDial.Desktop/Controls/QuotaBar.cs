using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace KoiDial.Controls;

/// <summary>
/// 配额窗口的细进度条：<see cref="Value"/>（0..100，已用百分比）画填充，<see cref="Pace"/> 画时间进度刻度。
/// 轨道、填充和刻度都是纯色画刷，浅色 / 深色主题下由调用方传入动态资源。
/// </summary>
public sealed class QuotaBar : Control
{
    private static readonly IBrush DefaultTrackBrush = new ImmutableSolidColorBrush(Color.Parse("#3094A3B8"));
    private static readonly IBrush DefaultFillBrush = new ImmutableSolidColorBrush(Color.Parse("#5FD08A"));
    private static readonly IBrush DefaultPaceBrush = new ImmutableSolidColorBrush(Color.Parse("#B0FFFFFF"));

    static QuotaBar()
    {
        AffectsRender<QuotaBar>(ValueProperty, PaceProperty, TrackBrushProperty, FillBrushProperty, PaceBrushProperty);
    }

    /// <summary>已用百分比 0..100。</summary>
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<QuotaBar, double>(nameof(Value), 0d);

    /// <summary>时间进度（窗口已过时间占比）0..100；为空或小于等于 0 时不画刻度。</summary>
    public static readonly StyledProperty<double?> PaceProperty =
        AvaloniaProperty.Register<QuotaBar, double?>(nameof(Pace));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<QuotaBar, IBrush?>(nameof(TrackBrush), DefaultTrackBrush);

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<QuotaBar, IBrush?>(nameof(FillBrush), DefaultFillBrush);

    public static readonly StyledProperty<IBrush?> PaceBrushProperty =
        AvaloniaProperty.Register<QuotaBar, IBrush?>(nameof(PaceBrush), DefaultPaceBrush);

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double? Pace
    {
        get => GetValue(PaceProperty);
        set => SetValue(PaceProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public IBrush? PaceBrush
    {
        get => GetValue(PaceBrushProperty);
        set => SetValue(PaceBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var radius = Math.Min(height / 2, width / 2);
        if (TrackBrush is { } track)
        {
            context.DrawRectangle(track, null,
                new RoundedRect(new Rect(0, 0, width, height), new CornerRadius(radius)));
        }

        var fraction = Math.Clamp(Value / 100d, 0d, 1d);
        if (fraction > 0 && FillBrush is { } fill)
        {
            var fillWidth = Math.Max(1.5, width * fraction);
            fillWidth = Math.Min(fillWidth, width);
            context.DrawRectangle(fill, null,
                new RoundedRect(new Rect(0, 0, fillWidth, height), new CornerRadius(Math.Min(radius, fillWidth / 2))));
        }

        if (Pace is { } pace && pace > 0 && pace < 100 && PaceBrush is { } paceBrush)
        {
            var x = width * Math.Clamp(pace / 100d, 0d, 1d);
            var pen = new Pen(paceBrush, 1.4);
            context.DrawLine(pen, new Point(x, -2), new Point(x, height + 2));
        }
    }
}
