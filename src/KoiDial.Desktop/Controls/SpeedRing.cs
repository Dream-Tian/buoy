using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace KoiDial.Controls;

/// <summary>
/// 「安静单环」实时速度表盘：只画一条圆弧轨道和一段随 <see cref="Progress"/> 扫过的前景弧。
///
/// 不画数字、状态文字和粒子；数字由外层用 TextBlock 叠在环中央，这样字号、字体和
/// 浅色 / 深色资源都继续由窗口自己掌控。
///
/// 角度约定和屏幕坐标一致：0° 在正右，90° 在下，270° 在上，顺时针增加。
/// 默认从 140°（左下）扫 260° 经顶部到 400°（右下）。
/// </summary>
public sealed class SpeedRing : Control
{
    private static readonly IBrush DefaultTrackBrush =
        new ImmutableSolidColorBrush(Color.Parse("#2A94A3B8"));

    private static readonly IBrush DefaultArcStartBrush =
        new ImmutableSolidColorBrush(Color.Parse("#63E5D3"));

    private static readonly IBrush DefaultArcEndBrush =
        new ImmutableSolidColorBrush(Color.Parse("#7CAFFF"));

    private const double IdleOpacity = 0.18;
    private const double Epsilon = 0.01;

    static SpeedRing()
    {
        AffectsRender<SpeedRing>(
            ProgressProperty,
            RingThicknessProperty,
            StartAngleProperty,
            SweepAngleProperty,
            TrackBrushProperty,
            ArcStartBrushProperty,
            ArcEndBrushProperty,
            IsIdleProperty);
    }

    /// <summary>前景弧占整条 <see cref="SweepAngle"/> 的比例，渲染时夹到 0..1。</summary>
    public static readonly StyledProperty<double> ProgressProperty =
        AvaloniaProperty.Register<SpeedRing, double>(nameof(Progress), 0d);

    /// <summary>轨道与弧的线宽（DIP）。太宽时会自动收窄到不为负的半径内。</summary>
    public static readonly StyledProperty<double> RingThicknessProperty =
        AvaloniaProperty.Register<SpeedRing, double>(nameof(RingThickness), 13d);

    /// <summary>弧的起点角度（度）。0 在正右，顺时针增加。</summary>
    public static readonly StyledProperty<double> StartAngleProperty =
        AvaloniaProperty.Register<SpeedRing, double>(nameof(StartAngle), 140d);

    /// <summary>弧总共扫过的角度（度）。负数表示逆时针；绝对值超过 360 时按 360 处理。</summary>
    public static readonly StyledProperty<double> SweepAngleProperty =
        AvaloniaProperty.Register<SpeedRing, double>(nameof(SweepAngle), 260d);

    /// <summary>整条轨道。默认是一个浅灰蓝色，在浅色 / 深色底上都不抢眼。</summary>
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<SpeedRing, IBrush?>(nameof(TrackBrush), DefaultTrackBrush);

    /// <summary>前景弧起点颜色。与 <see cref="ArcEndBrush"/> 都是纯色画刷时，沿起点到终点做线性渐变。</summary>
    public static readonly StyledProperty<IBrush?> ArcStartBrushProperty =
        AvaloniaProperty.Register<SpeedRing, IBrush?>(nameof(ArcStartBrush), DefaultArcStartBrush);

    /// <summary>前景弧终点颜色。</summary>
    public static readonly StyledProperty<IBrush?> ArcEndBrushProperty =
        AvaloniaProperty.Register<SpeedRing, IBrush?>(nameof(ArcEndBrush), DefaultArcEndBrush);

    /// <summary>
    /// 空闲状态：只把前景弧压暗，轨道保持可见。
    /// 不在这里把 <see cref="Progress"/> 改成 0，也不显示数字；空闲的“不说 0”由外层文字负责。
    /// </summary>
    public static readonly StyledProperty<bool> IsIdleProperty =
        AvaloniaProperty.Register<SpeedRing, bool>(nameof(IsIdle), false);

    public double Progress
    {
        get => GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public double RingThickness
    {
        get => GetValue(RingThicknessProperty);
        set => SetValue(RingThicknessProperty, value);
    }

    public double StartAngle
    {
        get => GetValue(StartAngleProperty);
        set => SetValue(StartAngleProperty, value);
    }

    public double SweepAngle
    {
        get => GetValue(SweepAngleProperty);
        set => SetValue(SweepAngleProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public IBrush? ArcStartBrush
    {
        get => GetValue(ArcStartBrushProperty);
        set => SetValue(ArcStartBrushProperty, value);
    }

    public IBrush? ArcEndBrush
    {
        get => GetValue(ArcEndBrushProperty);
        set => SetValue(ArcEndBrushProperty, value);
    }

    public bool IsIdle
    {
        get => GetValue(IsIdleProperty);
        set => SetValue(IsIdleProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 1 || height <= 1)
        {
            return;
        }

        var side = Math.Min(width, height);
        var thickness = double.IsFinite(RingThickness) && RingThickness > 0
            ? Math.Min(RingThickness, side * 0.45)
            : 0d;
        if (thickness <= 0)
        {
            return;
        }

        // 半径按短边算，圆心取控件中心；线帽需要 thickness / 2，再留 1px 抗锯齿。
        var radius = side / 2 - thickness / 2 - 1;
        if (radius <= 0.5)
        {
            return;
        }

        var startAngle = double.IsFinite(StartAngle) ? StartAngle : 140d;
        var sweep = double.IsFinite(SweepAngle) ? Math.Clamp(SweepAngle, -360d, 360d) : 260d;
        if (Math.Abs(sweep) < Epsilon)
        {
            return;
        }

        var center = new Point(width / 2, height / 2);
        var trackPen = new Pen(
            TrackBrush ?? DefaultTrackBrush,
            thickness,
            null,
            PenLineCap.Round,
            PenLineJoin.Round);

        DrawArc(context, trackPen, center, radius, startAngle, sweep);

        var progress = Progress;
        if (double.IsNaN(progress) || progress <= 0)
        {
            return;
        }

        progress = Math.Clamp(progress, 0d, 1d);
        var foregroundSweep = sweep * progress;
        if (Math.Abs(foregroundSweep) < Epsilon)
        {
            return;
        }

        var foregroundBrush = BuildForegroundBrush(center, radius, startAngle, sweep, width, height);
        var foregroundPen = new Pen(
            foregroundBrush,
            thickness,
            null,
            PenLineCap.Round,
            PenLineJoin.Round);

        // 只有空闲时叠一层透明度；正常时不需要额外的合成层。
        if (IsIdle)
        {
            using (context.PushOpacity(IdleOpacity))
            {
                DrawArc(context, foregroundPen, center, radius, startAngle, foregroundSweep);
            }
        }
        else
        {
            DrawArc(context, foregroundPen, center, radius, startAngle, foregroundSweep);
        }
    }

    /// <summary>
    /// 画一条弧。|sweep| 接近 360° 时用 EllipseGeometry；否则用 StreamGeometry + ArcTo。
    /// 弧永远只有描边、没有填充，并为圆头线帽留出 begin / end。
    /// </summary>
    private static void DrawArc(
        DrawingContext context,
        IPen pen,
        Point center,
        double radius,
        double startAngle,
        double sweep)
    {
        var geometry = BuildArcGeometry(center, radius, startAngle, sweep);
        if (geometry is null)
        {
            return;
        }

        context.DrawGeometry(null, pen, geometry);
    }

    private static Geometry? BuildArcGeometry(
        Point center,
        double radius,
        double startAngle,
        double sweep)
    {
        if (radius <= 0 || !double.IsFinite(sweep) || Math.Abs(sweep) < Epsilon)
        {
            return null;
        }

        // 整圈：ArcTo 拿相同起止点画不出完整椭圆，改用 EllipseGeometry。
        if (Math.Abs(sweep) >= 359.99)
        {
            return new EllipseGeometry(new Rect(
                center.X - radius,
                center.Y - radius,
                radius * 2,
                radius * 2));
        }

        var start = PointOnArc(center, radius, startAngle);
        var end = PointOnArc(center, radius, startAngle + sweep);
        var sweepDirection = sweep > 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, false);
            ctx.ArcTo(
                end,
                new Size(radius, radius),
                0d,
                Math.Abs(sweep) > 180d,
                sweepDirection);
            ctx.EndFigure(false);
        }

        return geometry;
    }

    /// <summary>
    /// 两个画刷都是纯色时，沿整条弧（起点到终点）做线性渐变；进度只决定画到哪一段。
    /// 如果传的是更复杂的画刷，就退回用 <see cref="ArcStartBrush"/>，不猜测它的内部颜色。
    /// </summary>
    private IBrush BuildForegroundBrush(
        Point center,
        double radius,
        double startAngle,
        double sweep,
        double width,
        double height)
    {
        var startBrush = ArcStartBrush ?? DefaultArcStartBrush;
        var endBrush = ArcEndBrush ?? DefaultArcEndBrush;

        if (startBrush is not ISolidColorBrush startSolid || endBrush is not ISolidColorBrush endSolid)
        {
            return startBrush;
        }

        var startColor = WithBrushOpacity(startSolid);
        var endColor = WithBrushOpacity(endSolid);
        if (startColor == endColor)
        {
            return startBrush;
        }

        var from = PointOnArc(center, radius, startAngle);
        var to = PointOnArc(center, radius, startAngle + sweep);

        // 起点等于终点（极角循环）时没有方向，退回到窗口的对角线。
        if (Math.Abs(to.X - from.X) < 0.5 && Math.Abs(to.Y - from.Y) < 0.5)
        {
            from = new Point(0, 0);
            to = new Point(width, height);
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(from.X, from.Y, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(to.X, to.Y, RelativeUnit.Absolute),
            GradientStops = new GradientStops
            {
                new GradientStop(startColor, 0d),
                new GradientStop(endColor, 1d)
            }
        };
    }

    private static Color WithBrushOpacity(ISolidColorBrush brush)
    {
        var color = brush.Color;
        var opacity = Math.Clamp(brush.Opacity, 0d, 1d);
        if (opacity >= 0.999)
        {
            return color;
        }

        return Color.FromArgb(
            (byte)Math.Round(color.A * opacity),
            color.R,
            color.G,
            color.B);
    }

    private static Point PointOnArc(Point center, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180d;
        return new Point(
            center.X + radius * Math.Cos(radians),
            center.Y + radius * Math.Sin(radians));
    }
}
