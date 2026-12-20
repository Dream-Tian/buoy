using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace KoiDial.Controls;

/// <summary>主窗口和历史窗口共用的设备状态入口。文字本身能区分状态，颜色只作辅助。</summary>
public sealed class SyncStatusButton : Button
{
    private readonly Ellipse _dot = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private SyncStatus? _shown;

    protected override Type StyleKeyOverride => typeof(Button);

    public SyncStatusButton()
    {
        IsVisible = false;
        Classes.Add("action");
        _dot.Classes.Add("sync-dot");
        Padding = new Thickness(9, 0);
        CornerRadius = new CornerRadius(14);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _dot, _title }
        };
        Click += (_, _) => App.ShowSettings("Device");
    }

    internal void ShowStatus(SyncStatus status)
    {
        if (_shown == status) return;
        _shown = status;
        IsVisible = status.Visible;
        _title.Text = status.Title;
        _dot.Classes.Set("sync-ok", status.Condition == SyncCondition.Complete);
        _dot.Classes.Set("sync-alert", status.Condition is SyncCondition.Older or SyncCondition.Partial);
        _dot.Classes.Set("sync-error", status.Condition == SyncCondition.Failed);
        AutomationProperties.SetName(this, $"{status.Title}，打开设备设置");
        ToolTip.SetTip(this, new TextBlock
        {
            Text = status.Description + "\n点击查看设备和同步详情。",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 330
        });
    }
}
