using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace KoiDial.Controls;

/// <summary>
/// 以 560×470 为设计基准等比放大界面。字号、表盘、图表和留白跟着窗口一起放大，
/// 而多出来的局部宽度或高度仍交给星号布局，不会拉伸字体或留下空边。
/// </summary>
public sealed class WindowScaleHost : Decorator
{
    public const double BaseWidth = 560;
    public const double BaseHeight = 470;

    private readonly ScaleTransform _transform = new(1, 1);
    private double _scale = 1;

    /// <summary>当前界面缩放倍率，最小为 1。</summary>
    public double Scale => _scale;

    public event EventHandler? ScaleChanged;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;
        if (!double.IsFinite(availableSize.Width) || !double.IsFinite(availableSize.Height))
        {
            child.Measure(availableSize);
            return child.DesiredSize;
        }

        var scale = ScaleFor(availableSize);
        child.Measure(new Size(availableSize.Width / scale, availableSize.Height / scale));
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;

        var scale = ScaleFor(finalSize);
        child.RenderTransformOrigin = RelativePoint.TopLeft;
        if (!ReferenceEquals(child.RenderTransform, _transform))
        {
            child.RenderTransform = _transform;
        }

        child.Arrange(new Rect(0, 0, finalSize.Width / scale, finalSize.Height / scale));
        if (Math.Abs(scale - _scale) > 0.0001)
        {
            _scale = scale;
            _transform.ScaleX = scale;
            _transform.ScaleY = scale;
            ScaleChanged?.Invoke(this, EventArgs.Empty);
        }

        return finalSize;
    }

    private static double ScaleFor(Size size)
    {
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height)
            || size.Width <= 0 || size.Height <= 0)
        {
            return 1;
        }

        return Math.Max(1, Math.Min(size.Width / BaseWidth, size.Height / BaseHeight));
    }
}
