using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KoiDial.Live;

namespace KoiDial;

public partial class MainWindow
{
    private readonly record struct LiveScope(string Source, LiveSessionKey? Session = null);
    private LiveScope? _liveScope;
    private readonly HashSet<string> _expandedSources = [];
    private readonly Dictionary<LiveScope, LiveRow> _liveRows = [];

    private void NowOverview_Click(object? sender, RoutedEventArgs e)
    {
        _liveScope = null;
        RenderNow();
    }

    private void RenderNow()
    {
        var settings = App.Settings;
        var enabled = settings.EnabledLiveSources;
        var frame = settings.HasEnabledLiveSource ? _liveFrame : null;
        var sources = frame?.Sources.Where(s => enabled.Contains(s.SourceId) && HasActivity(s)).ToArray() ?? [];
        var source = sources.FirstOrDefault(s => s.SourceId == _liveScope?.Source);
        var session = source?.Sessions.FirstOrDefault(s => s.Key == _liveScope?.Session && HasActivity(s));
        if (source is null || (_liveScope?.Session is not null && session is null))
        {
            _liveScope = null;
            source = null;
        }

        LiveMeterFrame? meter = session ?? (LiveMeterFrame?)source ?? frame;
        NowTodayInputText.Text = meter is null ? "—" : FormatCount(meter.InputTokensToday);
        NowTodayOutputText.Text = meter is null ? "—" : FormatCount(meter.OutputTokensToday);
        NowTodayRequestsText.Text = meter?.RequestsToday.ToString("N0") ?? "—";
        NowOverviewButton.IsVisible = _liveScope.HasValue;
        NowChartStartLabel.Text = ChartRangeLabel();
        NowSparkline.Measured = meter?.MeasuredOutputBuckets.TakeLast(_liveChartSeconds).ToArray() ?? [];
        NowSparkline.Estimated = meter?.EstimatedOutputBuckets.TakeLast(_liveChartSeconds).ToArray() ?? [];
        var speed = meter?.OutputSpeed ?? 0;
        var hasSpeed = speed > 0.05;
        NowSpeedText.Text = hasSpeed ? FormatRate(speed) : "–";
        NowSpeedText.FontSize = NowSpeedText.Text.Length > 4 ? 23 : 32;
        NowRing.Progress = GaugeProgress(speed);
        NowRing.IsIdle = !hasSpeed;
        NowEstimateText.IsVisible = hasSpeed && meter is { EstimatedShare: > 0 };
        if (NowEstimateText.IsVisible && meter is not null)
            NowEstimateText.Text = meter.EstimatedShare < 0.01 ? "< 1% 估算" : $"≈ {meter.EstimatedShare * 100:0}% 估算";

        SetNowStatusVisual(hasSpeed || meter?.IsGenerating == true);
        var selectedName = RenderNowSources(sources);
        if (meter is null)
        {
            _expandedSources.Clear();
            NowStatusText.Text = !settings.HasEnabledLiveSource ? "已关闭" : _liveError is null ? "读取中" : "读取失败";
            NowActiveTitleText.Text = !settings.HasEnabledLiveSource ? "实时速度已关闭"
                : _liveError is null ? "正在读取本机会话…" : "暂时无法读取本机会话";
            ToolTip.SetTip(NowActiveTitleText, null);
            NowActiveDetailText.Text = settings.HasEnabledLiveSource
                ? _liveError ?? string.Join(" · ", enabled.Select(LiveSources.DisplayName))
                : "在设置 → 来源里开启本机会话来源";
            NowAveragesText.Text = "";
            NowPeakText.Text = "今日实测峰值 —";
            return;
        }

        NowStatusText.Text = meter.IsGenerating ? hasSpeed ? "生成中" : "等待样本"
            : meter.ToolAgents > 0 ? "调用工具" : meter.WaitingAgents > 0 ? "等待日志"
            : hasSpeed ? "刚刚输出" : "空闲";
        var title = source is null ? "全部来源" : LiveSources.DisplayName(source.SourceId);
        if (session is not null) title += $" · {selectedName ?? SessionName(session)}";
        else if (meter.IsGenerating) title += $" · {meter.GeneratingAgents} 个会话生成中";
        else if (meter.ToolAgents > 0) title += $" · {meter.ToolAgents} 个会话调用工具";
        else if (source is null) title += " · 合计";
        NowActiveTitleText.Text = title;
        ToolTip.SetTip(NowActiveTitleText, session is null ? title : SessionTip(session, title));
        NowActiveDetailText.Text = _liveRead is not null && _liveRead.Sources.Where(s => s.Enabled).All(s => !s.RootExists)
                ? "未找到已开启来源的会话目录"
                : $"近 1 分钟输入 {FormatCount(meter.InputTokensLastMinute)} token"
                    + (meter.WaitingAgents > 0 ? $"  ·  {meter.WaitingAgents} 个会话等待日志" : "");
        NowAveragesText.Text = $"今日均速 (tok/s)   全程 {Rate(meter.AverageToday)}  ·  生成 {Rate(meter.GenerationAverageToday)}";
        ToolTip.SetTip(NowAveragesText, $"全程含首字等待。生成均速有 {meter.GenerationSamplesToday} 条有效样本，按生成时长加权。");
        NowPeakText.Text = meter.PeakToday is { } peak && meter.PeakAtMs is { } at
            ? $"今日实测峰值 {FormatRate(peak)} tok/s · {DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime:HH:mm}"
            : "今日实测峰值 —";

        static string Rate(double? value) => value.HasValue ? FormatRate(value.Value) : "–";
    }

    private static bool HasActivity(LiveMeterFrame meter) =>
        meter.RequestsToday > 0 || meter.InputTokensLastMinute > 0 || meter.OutputSpeed > 0.05
        || meter.IsGenerating || meter.ToolAgents > 0 || meter.WaitingAgents > 0;

    private static string SessionName(LiveSessionFrame session)
    {
        var agent = session.Agent;
        var name = agent.SessionTitle ?? agent.Project ?? "未命名会话";
        return agent.IsSubagent ? $"子会话 · {name}" : name;
    }

    private static string SessionTip(LiveSessionFrame session, string name)
    {
        var agent = session.Agent;
        var bytes = Encoding.UTF8.GetBytes($"{agent.Id}\0{agent.SessionId}");
        var suffix = Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 3));
        var details = new[] { agent.SessionTitle is null ? null : agent.Project, agent.Model, $"#{suffix}" };
        return $"{name}\n{string.Join(" · ", details.Where(s => !string.IsNullOrWhiteSpace(s)))}";
    }

    private string? RenderNowSources(LiveSourceFrame[] sources)
    {
        if (sources.Length == 0)
        {
            _liveRows.Clear();
            NowSourcesPanel.Children.Clear();
            if (_liveFrame is not null && App.Settings.HasEnabledLiveSource)
                NowSourcesPanel.Children.Add(new TextBlock
                {
                    Text = "今天还没有本机会话记录", FontSize = 11,
                    Foreground = Brush("AppMutedBrush"), Margin = new Thickness(0, 5, 0, 4)
                });
            return null;
        }

        // 保持同一行的按钮实例，避免半秒刷新打断点击、键盘焦点或滚动。
        var visible = new HashSet<LiveScope>();
        string? selectedName = null;
        foreach (var source in sources)
        {
            var id = source.SourceId;
            var expanded = _expandedSources.Contains(id);
            var sessions = source.Sessions.Where(HasActivity).ToArray();
            Update(new LiveScope(id), source, $"{LiveSources.DisplayName(id)}  ·  {sessions.Length}");
            if (!expanded) continue;
            // 先按稳定的会话顺序区分同名项，避免生成状态变化时编号跟着跳动。
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var named = sessions.Select(session =>
            {
                var name = SessionName(session);
                var number = counts[name] = counts.GetValueOrDefault(name) + 1;
                return (session, label: number == 1 ? name : $"{name} ({number})");
            });
            foreach (var (session, label) in named.OrderByDescending(s => s.session.IsGenerating || s.session.OutputSpeed > 0.05)
                         .ThenByDescending(s => s.session.ToolAgents + s.session.WaitingAgents))
            {
                var scope = new LiveScope(id, session.Key);
                if (scope == _liveScope) selectedName = label;
                Update(scope, session, label);
            }
        }

        foreach (var key in _liveRows.Keys.Where(k => !visible.Contains(k)).ToArray())
            _liveRows.Remove(key);
        while (NowSourcesPanel.Children.Count > visible.Count)
            NowSourcesPanel.Children.RemoveAt(visible.Count);
        return selectedName;

        void Update(LiveScope scope, LiveMeterFrame meter, string name)
        {
            var index = visible.Count;
            visible.Add(scope);
            if (!_liveRows.TryGetValue(scope, out var row))
                _liveRows[scope] = row = new LiveRow(this, scope);
            row.Update(this, scope, meter, name);
            var children = NowSourcesPanel.Children;
            if (index < children.Count && children[index] == row.Container) return;
            children.Remove(row.Container);
            children.Insert(index, row.Container);
        }
    }

    private sealed class LiveRow
    {
        public Grid Container { get; } = new() { Height = 23, ColumnDefinitions = new("22,*") };
        private readonly Button _select = new() { Classes = { "liveRow" }, Height = 22 };
        private readonly Button? _toggle;
        private readonly Ellipse _dot = new() { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _input = Number(), _speed = Number(), _today = Number(), _cache = Number();

        private static TextBlock Number() => new() { FontSize = 11, TextAlignment = TextAlignment.Right };

        public LiveRow(MainWindow owner, LiveScope scope)
        {
            var isSource = scope.Session is null;
            if (isSource)
            {
                _toggle = new Button
                {
                    Classes = { "liveRow" }, Width = 20, Height = 20,
                    Content = new TextBlock { FontSize = 13, TextAlignment = TextAlignment.Center }
                };
                _toggle.Click += (_, _) =>
                {
                    if (!owner._expandedSources.Add(scope.Source))
                    {
                        owner._expandedSources.Remove(scope.Source);
                        if (owner._liveScope?.Source == scope.Source) owner._liveScope = scope;
                    }
                    owner.RenderNow();
                };
                Container.Children.Add(_toggle);
            }

            _name.FontSize = isSource ? 12 : 11;
            var grid = new Grid { ColumnDefinitions = new("13,*,62,72,66,70") };
            if (!isSource)
            {
                grid.Margin = new Thickness(16, 0, 0, 0);
                _dot.Width = _dot.Height = 4;
            }
            Control[] cells = [_dot, _name, _input, _speed, _today, _cache];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i].VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(cells[i], i);
                grid.Children.Add(cells[i]);
            }
            _select.Content = grid;
            _select.Click += (_, _) =>
            {
                owner._liveScope = scope;
                owner._expandedSources.Add(scope.Source);
                owner.RenderNow();
            };
            Grid.SetColumn(_select, 1);
            Container.Children.Add(_select);
        }

        public void Update(MainWindow owner, LiveScope scope, LiveMeterFrame meter, string name)
        {
            var active = owner._liveScope == scope;
            _select.Classes.Set("active", active);
            if (_toggle?.Content is TextBlock arrow)
            {
                arrow.Text = owner._expandedSources.Contains(scope.Source) ? "▾" : "▸";
                arrow.Foreground = owner.Brush("AppMutedBrush");
            }
            _dot.Fill = owner.Brush(_toggle is not null ? LiveSources.BrushKey(scope.Source)
                : meter.IsGenerating || meter.OutputSpeed > 0.05 ? "AppLiveStartBrush" : "AppSubtleBrush");
            _name.Text = name;
            if (meter is LiveSessionFrame session)
                ToolTip.SetTip(_select, SessionTip(session, name));
            _name.Foreground = owner.Brush(active ? "AppLiveStartBrush" : "AppTextBrush");
            _input.Text = meter.InputTokensLastMinute > 0 ? FormatCount(meter.InputTokensLastMinute) : "–";
            _today.Text = meter.OutputTokensToday > 0 ? FormatCount(meter.OutputTokensToday) : "–";
            _cache.Text = FormatPercent(meter.CacheHitRateToday);
            ToolTip.SetTip(_cache, meter.CacheHitRateToday is null
                ? null
                : $"今日缓存命中 {FormatCount(meter.CachedInputTokensToday)} / 输入 {FormatCount(meter.InputTokensToday)}");
            _input.Foreground = _today.Foreground = _cache.Foreground = owner.Brush("AppMutedBrush");
            _speed.Text = meter.OutputSpeed > 0.05
                ? (meter.EstimatedShare > 0 ? "≈ " : "") + FormatRate(meter.OutputSpeed)
                : meter.IsGenerating ? "等待样本" : meter.WaitingAgents > 0 ? "等待日志" : meter.ToolAgents > 0 ? "工具中" : "–";
            _speed.Foreground = owner.Brush(meter.OutputSpeed > 0.05 ? "AppTextBrush" : "AppMutedBrush");
        }
    }

    private static string FormatPercent(double? value) =>
        value is { } ratio ? $"{ratio * 100:0.#}%" : "–";
}
