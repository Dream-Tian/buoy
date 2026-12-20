using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace KoiDial.Controls;

/// <summary>用量面板里的一根柱：轴标签、悬停时显示的完整时间范围，以及当前指标的数值。</summary>
public sealed record UsageTrendPoint(string Label, string TooltipLabel, double Value);

/// <summary>
/// 托盘用量面板的柱状趋势图。不依赖第三方图表库：
/// 柱形、坐标轴标签和悬停提示都直接绘制，跟随窗口尺寸自动排布。
/// </summary>
public sealed class UsageTrendChart : Control
{
    private const double PlotLeft = 49;
    private const double PlotRight = 5;
    private const double PlotTop = 12;
    private const double PlotBottom = 22;
    private const double LabelFontSize = 9.5;
    private const double TooltipFontSize = 10.5;

    private static readonly IBrush DefaultBarBrush =
        new ImmutableSolidColorBrush(Color.Parse("#31C1EE"));
    private static readonly IBrush DefaultAxisBrush =
        new ImmutableSolidColorBrush(Color.Parse("#6F7680"));
    private static readonly IBrush DefaultGridBrush =
        new ImmutableSolidColorBrush(Color.Parse("#C8CDD5"));
    private static readonly IBrush DefaultHoverBrush =
        new ImmutableSolidColorBrush(Color.Parse("#14000000"));
    private static readonly IBrush DefaultTooltipBrush =
        new ImmutableSolidColorBrush(Color.Parse("#EE20232B"));

    static UsageTrendChart()
    {
        AffectsRender<UsageTrendChart>(
            BarBrushProperty,
            AxisBrushProperty,
            GridBrushProperty,
            HoverBrushProperty,
            TooltipBrushProperty,
            FontFamilyProperty);
    }

    public static readonly StyledProperty<IBrush?> BarBrushProperty =
        AvaloniaProperty.Register<UsageTrendChart, IBrush?>(nameof(BarBrush), DefaultBarBrush);

    public static readonly StyledProperty<IBrush?> AxisBrushProperty =
        AvaloniaProperty.Register<UsageTrendChart, IBrush?>(nameof(AxisBrush), DefaultAxisBrush);

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<UsageTrendChart, IBrush?>(nameof(GridBrush), DefaultGridBrush);

    public static readonly StyledProperty<IBrush?> HoverBrushProperty =
        AvaloniaProperty.Register<UsageTrendChart, IBrush?>(nameof(HoverBrush), DefaultHoverBrush);

    public static readonly StyledProperty<IBrush?> TooltipBrushProperty =
        AvaloniaProperty.Register<UsageTrendChart, IBrush?>(nameof(TooltipBrush), DefaultTooltipBrush);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<UsageTrendChart, FontFamily>(
            nameof(FontFamily), FontManager.Current.DefaultFontFamily);

    private IReadOnlyList<UsageTrendPoint> _points = Array.Empty<UsageTrendPoint>();
    private Func<double, string> _axisFormatter = DefaultFormat;
    private Func<double, string> _valueFormatter = DefaultFormat;
    private string? _message = "暂无用量";
    private int _hoverIndex = -1;
    private double _plotLeft;
    private double _plotTop;
    private double _plotWidth;
    private double _plotHeight;
    private double _step;
    private double _axisMax;

    public IBrush? BarBrush
    {
        get => GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    public IBrush? AxisBrush
    {
        get => GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? HoverBrush
    {
        get => GetValue(HoverBrushProperty);
        set => SetValue(HoverBrushProperty, value);
    }

    public IBrush? TooltipBrush
    {
        get => GetValue(TooltipBrushProperty);
        set => SetValue(TooltipBrushProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public void SetData(
        IReadOnlyList<UsageTrendPoint> points,
        Func<double, string> axisFormatter,
        Func<double, string> valueFormatter)
    {
        _points = points;
        _axisFormatter = axisFormatter;
        _valueFormatter = valueFormatter;
        _message = null;
        _hoverIndex = -1;
        InvalidateVisual();
    }

    public void SetMessage(string message)
    {
        _points = Array.Empty<UsageTrendPoint>();
        _message = message;
        _hoverIndex = -1;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_points.Count == 0 || _step <= 0)
        {
            return;
        }

        var pointer = e.GetPosition(this);
        var index = (int)Math.Floor((pointer.X - _plotLeft) / _step);
        if (pointer.X < _plotLeft || pointer.X >= _plotLeft + _plotWidth
            || pointer.Y < _plotTop - 6 || pointer.Y > _plotTop + _plotHeight + PlotBottom
            || index < 0 || index >= _points.Count)
        {
            index = -1;
        }

        if (index != _hoverIndex)
        {
            _hoverIndex = index;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 90 || height < 64)
        {
            return;
        }

        _plotLeft = PlotLeft;
        _plotTop = PlotTop;
        _plotWidth = width - PlotLeft - PlotRight;
        _plotHeight = height - PlotTop - PlotBottom;
        _step = _points.Count > 0 ? _plotWidth / _points.Count : 0;
        if (_plotWidth <= 20 || _plotHeight <= 20)
        {
            return;
        }

        var axisBrush = AxisBrush ?? DefaultAxisBrush;
        var gridBrush = GridBrush ?? DefaultGridBrush;
        var barBrush = BarBrush ?? DefaultBarBrush;
        var baseline = _plotTop + _plotHeight;
        _axisMax = NiceCeiling(_points.Count > 0 ? _points.Max(point => point.Value) : 0);

        var gridPen = new Pen(gridBrush, 1);
        var baselinePen = new Pen(gridBrush, 1.2);
        for (var index = 0; index <= 2; index++)
        {
            var fraction = index / 2d;
            var y = baseline - _plotHeight * fraction;
            context.DrawLine(index == 0 ? baselinePen : gridPen,
                new Point(_plotLeft, y), new Point(_plotLeft + _plotWidth, y));
            if (_axisMax > 0)
            {
                var label = FormatText(_axisFormatter(_axisMax * fraction), LabelFontSize, axisBrush);
                context.DrawText(label, new Point(_plotLeft - 8 - label.Width, y - label.Height / 2));
            }
        }

        if (_points.Count == 0)
        {
            DrawMessage(context, _message ?? string.Empty, axisBrush, width, height);
            return;
        }

        if (_axisMax <= 0)
        {
            var zeroLabel = FormatText(_axisFormatter(0), LabelFontSize, axisBrush);
            context.DrawText(zeroLabel, new Point(_plotLeft - 8 - zeroLabel.Width, baseline - zeroLabel.Height / 2));
            DrawMessage(context, _message ?? "暂无用量", axisBrush, width, height);
            return;
        }

        DrawXAxisLabels(context, axisBrush);
        DrawBars(context, barBrush);
        if (_hoverIndex >= 0 && _hoverIndex < _points.Count)
        {
            DrawHoverTooltip(context, width, height);
        }
    }

    private void DrawBars(DrawingContext context, IBrush barBrush)
    {
        var baseline = _plotTop + _plotHeight;
        var barWidth = Math.Clamp(_step * (_points.Count == 1 ? 0.2 : 0.42), 3, 18);
        var hoverBrush = HoverBrush ?? DefaultHoverBrush;

        for (var index = 0; index < _points.Count; index++)
        {
            var centerX = _plotLeft + (index + 0.5) * _step;
            if (index == _hoverIndex)
            {
                var hoverRect = new Rect(centerX - _step / 2 + 2, _plotTop - 2,
                    Math.Max(2, _step - 4), _plotHeight + 4);
                context.DrawRectangle(hoverBrush, null, new RoundedRect(hoverRect, 7));
            }

            var value = _points[index].Value;
            if (!double.IsFinite(value) || value <= 0)
            {
                continue;
            }

            var barHeight = Math.Clamp(value / _axisMax, 0.01, 1) * _plotHeight;
            barHeight = Math.Max(barHeight, 2);
            var rect = new Rect(centerX - barWidth / 2, baseline - barHeight, barWidth, barHeight);
            var radius = Math.Min(3.5, barWidth / 2);
            context.DrawRectangle(barBrush, null,
                new RoundedRect(rect, radius, radius, 0, 0));
        }
    }

    private void DrawXAxisLabels(DrawingContext context, IBrush axisBrush)
    {
        var count = _points.Count;
        var maxLabels = Math.Max(4, (int)(_plotWidth / 62));
        if (count <= maxLabels)
        {
            for (var index = 0; index < count; index++)
            {
                DrawXAxisLabel(context, index, axisBrush);
            }

            return;
        }

        var step = Math.Max(1, (int)Math.Ceiling((count - 1) / (double)(maxLabels - 1)));
        for (var index = 0; index < count; index += step)
        {
            DrawXAxisLabel(context, index, axisBrush);
        }

        if ((count - 1) % step != 0)
        {
            DrawXAxisLabel(context, count - 1, axisBrush);
        }
    }

    private void DrawXAxisLabel(DrawingContext context, int index, IBrush axisBrush)
    {
        var label = FormatText(_points[index].Label, LabelFontSize, axisBrush);
        var centerX = _plotLeft + (index + 0.5) * _step;
        var x = Math.Clamp(centerX - label.Width / 2, 2, Math.Max(2, Bounds.Width - label.Width - 2));
        context.DrawText(label, new Point(x, _plotTop + _plotHeight + 7));
    }

    private void DrawHoverTooltip(DrawingContext context, double width, double height)
    {
        var point = _points[_hoverIndex];
        var title = FormatText(point.TooltipLabel, TooltipFontSize, Brushes.White);
        var valueText = FormatText(_valueFormatter(point.Value), 12, Brushes.White, FontWeight.SemiBold);
        const double padX = 8;
        const double padY = 5;
        const double gap = 2;
        var cardWidth = Math.Max(title.Width, valueText.Width) + padX * 2;
        var cardHeight = title.Height + gap + valueText.Height + padY * 2;
        var centerX = _plotLeft + (_hoverIndex + 0.5) * _step;
        var value = point.Value;
        var barTop = value > 0
            ? _plotTop + _plotHeight - Math.Clamp(value / _axisMax, 0.01, 1) * _plotHeight
            : _plotTop + _plotHeight;

        var x = centerX + 12;
        if (x + cardWidth > width - 2)
        {
            x = centerX - 12 - cardWidth;
        }

        x = Math.Clamp(x, 2, Math.Max(2, width - cardWidth - 2));
        var y = Math.Clamp(barTop - cardHeight - 7, 2, Math.Max(2, height - cardHeight - 2));
        var cardRect = new Rect(x, y, cardWidth, cardHeight);
        context.DrawRectangle(TooltipBrush ?? DefaultTooltipBrush, null,
            new RoundedRect(cardRect, new CornerRadius(8)));
        context.DrawText(title, new Point(x + padX, y + padY));
        context.DrawText(valueText, new Point(x + padX, y + padY + title.Height + gap));
    }

    private void DrawMessage(DrawingContext context, string message, IBrush brush, double width, double height)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        var text = FormatText(message, 12.5, brush);
        context.DrawText(text, new Point(
            Math.Max(2, (width - text.Width) / 2),
            Math.Max(2, _plotTop + (_plotHeight - text.Height) / 2)));
    }

    private FormattedText FormatText(string text, double size, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily ?? FontManager.Current.DefaultFontFamily, FontStyle.Normal, weight), size, brush);

    private static double NiceCeiling(double value)
    {
        if (!double.IsFinite(value) || value <= 0)
        {
            return 0;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        var normalized = value / magnitude;
        var nice = normalized switch
        {
            <= 1 => 1,
            <= 1.5 => 1.5,
            <= 2 => 2,
            <= 2.5 => 2.5,
            <= 3 => 3,
            <= 4 => 4,
            <= 5 => 5,
            <= 6 => 6,
            <= 8 => 8,
            _ => 10
        };
        return nice * magnitude;
    }

    private static string DefaultFormat(double value) =>
        value >= 1_000_000 ? $"{value:0.#}M" : value.ToString("0.##", CultureInfo.InvariantCulture);
}
