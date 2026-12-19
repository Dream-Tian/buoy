using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace KoiDial.Controls;

/// <summary>
/// 「现在」页的轻量实时曲线：下方很淡的面积 + 实测折线 + 末尾的估算虚线。
///
/// <para>
/// <see cref="Measured"/> 与 <see cref="Estimated"/> 是同一时间轴的逐桶数值（通常是从旧到新的
/// 300 个 1 秒桶），每个桶的总速度 = measured + estimated。数组长度可以不同，缺失位置按 0 处理。
/// 赋值新数组即自动重绘；如果原位修改同一个列表的内容，请再调用一次 <see cref="Visual.InvalidateVisual"/>。
/// </para>
/// <para>
/// 全部为 0 或没有数据时只画浅网格。这里不负责采样、算速度或估算占比，只做表现。
/// </para>
/// </summary>
public sealed class LiveSparkline : Control
{
    private static readonly IBrush DefaultLineBrush =
        new ImmutableSolidColorBrush(Color.Parse("#76E2D2"));

    private static readonly IBrush DefaultEstimatedBrush =
        new ImmutableSolidColorBrush(Color.Parse("#A5EFE2"));

    private static readonly IBrush DefaultGridBrush =
        new ImmutableSolidColorBrush(Color.Parse("#2294A3B8"));

    static LiveSparkline()
    {
        AffectsRender<LiveSparkline>(
            MeasuredProperty,
            EstimatedProperty,
            LineBrushProperty,
            EstimatedBrushProperty,
            FillBrushProperty,
            GridBrushProperty,
            LineThicknessProperty);
    }

    /// <summary>逐桶实测速度（tok/s），旧 → 新。</summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> MeasuredProperty =
        AvaloniaProperty.Register<LiveSparkline, IReadOnlyList<double>?>(nameof(Measured));

    /// <summary>逐桶估算速度（tok/s），旧 → 新；通常只有最右边的一段非零。</summary>
    public static readonly StyledProperty<IReadOnlyList<double>?> EstimatedProperty =
        AvaloniaProperty.Register<LiveSparkline, IReadOnlyList<double>?>(nameof(Estimated));

    /// <summary>实测折线颜色。默认青绿，和 SpeedRing 的起点色一致。</summary>
    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<LiveSparkline, IBrush?>(nameof(LineBrush), DefaultLineBrush);

    /// <summary>估算虚线的颜色，应比实测线更淡。</summary>
    public static readonly StyledProperty<IBrush?> EstimatedBrushProperty =
        AvaloniaProperty.Register<LiveSparkline, IBrush?>(nameof(EstimatedBrush), DefaultEstimatedBrush);

    /// <summary>曲线下方的填充。留空时用 <see cref="LineBrush"/> 以约 12% 透明度填充。</summary>
    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<LiveSparkline, IBrush?>(nameof(FillBrush));

    /// <summary>横向浅网格的颜色。</summary>
    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<LiveSparkline, IBrush?>(nameof(GridBrush), DefaultGridBrush);

    /// <summary>实测线宽（DIP），估算虚线和它同宽。</summary>
    public static readonly StyledProperty<double> LineThicknessProperty =
        AvaloniaProperty.Register<LiveSparkline, double>(nameof(LineThickness), 1.6d);

    public IReadOnlyList<double>? Measured
    {
        get => GetValue(MeasuredProperty);
        set => SetValue(MeasuredProperty, value);
    }

    public IReadOnlyList<double>? Estimated
    {
        get => GetValue(EstimatedProperty);
        set => SetValue(EstimatedProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? EstimatedBrush
    {
        get => GetValue(EstimatedBrushProperty);
        set => SetValue(EstimatedBrushProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public double LineThickness
    {
        get => GetValue(LineThicknessProperty);
        set => SetValue(LineThicknessProperty, value);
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

        var thickness = double.IsFinite(LineThickness) && LineThickness > 0
            ? Math.Min(LineThickness, 6d)
            : 1.6d;
        var padding = Math.Max(1.75d, thickness / 2 + 1);
        var left = padding;
        var right = width - padding;
        var top = padding;
        var bottom = height - padding;
        if (right <= left || bottom <= top)
        {
            return;
        }

        var gridBrush = GridBrush ?? DefaultGridBrush;
        var gridPen = new Pen(gridBrush, 1d, null, PenLineCap.Flat, PenLineJoin.Miter);
        for (var index = 0; index < 3; index++)
        {
            // 三条等距横线；最下面那条就是零基线。不要画竖线，保持这块很轻。
            var y = top + (bottom - top) * index / 2d;
            context.DrawLine(gridPen, new Point(left, y), new Point(right, y));
        }

        var measuredSource = Measured;
        var estimatedSource = Estimated;
        var count = Math.Max(measuredSource?.Count ?? 0, estimatedSource?.Count ?? 0);
        if (count <= 0)
        {
            return;
        }

        var measured = new double[count];
        var estimated = new double[count];
        var total = new double[count];
        var maximum = 0d;
        for (var index = 0; index < count; index++)
        {
            var m = ValueAt(measuredSource, index);
            var e = ValueAt(estimatedSource, index);
            measured[index] = m;
            estimated[index] = e;
            total[index] = m + e;
            if (total[index] > maximum)
            {
                maximum = total[index];
            }
        }

        if (!double.IsFinite(maximum) || maximum <= 0)
        {
            return;
        }

        // 顶部留一点余量，最高点不要被线宽切到。
        var scale = maximum * 1.06d;
        var plotWidth = right - left;
        var plotHeight = bottom - top;

        double X(int index) => count == 1
            ? (left + right) / 2
            : left + plotWidth * index / (count - 1d);

        double Y(double value) => bottom - plotHeight * Math.Clamp(value / scale, 0d, 1d);

        var lineBrush = LineBrush ?? DefaultLineBrush;
        var estimatedBrush = EstimatedBrush ?? DefaultEstimatedBrush;

        // 先把整体（实测 + 估算）下面填一层极淡的面积。
        if (count >= 2)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(X(0), bottom), true);
                for (var index = 0; index < count; index++)
                {
                    ctx.LineTo(new Point(X(index), Y(total[index])));
                }

                ctx.LineTo(new Point(X(count - 1), bottom));
                ctx.EndFigure(true);
            }

            if (FillBrush is not null)
            {
                context.DrawGeometry(FillBrush, null, area);
            }
            else
            {
                using (context.PushOpacity(0.12d))
                {
                    context.DrawGeometry(lineBrush, null, area);
                }
            }
        }

        // 实测线：从第一个到最后一个非零实测点；中间的空桶就让它落回基线。
        var firstMeasured = -1;
        var lastMeasured = -1;
        for (var index = 0; index < count; index++)
        {
            if (measured[index] > 0)
            {
                if (firstMeasured < 0)
                {
                    firstMeasured = index;
                }

                lastMeasured = index;
            }
        }

        var linePen = new Pen(
            lineBrush,
            thickness,
            null,
            PenLineCap.Round,
            PenLineJoin.Round);

        if (lastMeasured > firstMeasured)
        {
            context.DrawGeometry(
                null,
                linePen,
                BuildPolyline(firstMeasured, lastMeasured, X, Y, measured));
        }
        else if (lastMeasured == firstMeasured && lastMeasured >= 0)
        {
            // 只有一个点也要能看见。
            DrawDot(context, lineBrush, new Point(X(lastMeasured), Y(measured[lastMeasured])), thickness);
        }

        // 估算虚线：每个连续的非零估算段，从前一个点（实测或前一个估算）连过去，
        // 因此看起来是一条从实测末端自然接出来的尾巴。
        var dashStyle = new DashStyle(new double[] { 4d, 3d }, 0d);
        var estimatedPen = new Pen(
            estimatedBrush,
            thickness,
            dashStyle,
            PenLineCap.Round,
            PenLineJoin.Round);

        var index2 = 0;
        while (index2 < count)
        {
            if (estimated[index2] <= 0)
            {
                index2++;
                continue;
            }

            var runStart = index2;
            while (index2 + 1 < count && estimated[index2 + 1] > 0)
            {
                index2++;
            }

            var runEnd = index2;
            var connectFrom = runStart > 0 ? runStart - 1 : runStart;
            if (runEnd > connectFrom)
            {
                context.DrawGeometry(
                    null,
                    estimatedPen,
                    BuildPolyline(connectFrom, runEnd, X, Y, total));
            }
            else if (runEnd == connectFrom)
            {
                DrawDot(context, estimatedBrush, new Point(X(runEnd), Y(total[runEnd])), thickness);
            }

            index2++;
        }
    }

    private static double ValueAt(IReadOnlyList<double>? source, int index)
    {
        if (source is null || index < 0 || index >= source.Count)
        {
            return 0d;
        }

        var value = source[index];
        return double.IsFinite(value) && value > 0 ? value : 0d;
    }

    private static Geometry BuildPolyline(
        int first,
        int last,
        Func<int, double> x,
        Func<double, double> y,
        double[] values)
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(x(first), y(values[first])), false);
            for (var index = first + 1; index <= last; index++)
            {
                ctx.LineTo(new Point(x(index), y(values[index])));
            }

            ctx.EndFigure(false);
        }

        return geometry;
    }

    private static void DrawDot(DrawingContext context, IBrush brush, Point center, double thickness)
    {
        var radius = Math.Max(1.5d, thickness * 1.05d);
        var geometry = new EllipseGeometry(new Rect(
            center.X - radius,
            center.Y - radius,
            radius * 2,
            radius * 2));
        context.DrawGeometry(brush, null, geometry);
    }
}
