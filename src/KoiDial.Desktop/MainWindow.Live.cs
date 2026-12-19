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
    private readonly record struct LiveScope(string Source, LiveSessionKey? Session = null, LiveSessionKey? Member = null);
    private LiveScope? _liveScope;
    private readonly HashSet<string> _expandedSources = [];
    private readonly HashSet<LiveSessionKey> _expandedSessions = [];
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
        var session = source?.Conversations.FirstOrDefault(s => s.Key == _liveScope?.Session && HasActivity(s));
        if (session is not null && _liveScope is { Member: { } member } selected)
        {
            var detail = session.Members.FirstOrDefault(s => s.Key == member && HasActivity(s));
            if (detail is null) _liveScope = selected with { Member = null };
            else session = detail;
        }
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
        NowSparkline.Measured = ChartSamples(meter?.MeasuredOutputBuckets, NowSparkline.Measured);
        NowSparkline.Estimated = ChartSamples(meter?.EstimatedOutputBuckets, NowSparkline.Estimated);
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
            _expandedSessions.Clear();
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
        else if (meter.IsGenerating) title += $" · {meter.GeneratingAgents} 个智能体生成中";
        else if (meter.ToolAgents > 0) title += $" · {meter.ToolAgents} 个智能体调用工具";
        else if (source is null) title += " · 合计";
        NowActiveTitleText.Text = title;
        ToolTip.SetTip(NowActiveTitleText, session is null ? title : SessionTip(session, title));
        NowActiveDetailText.Text = _liveRead is not null && _liveRead.Sources.Where(s => s.Enabled).All(s => !s.RootExists)
                ? "未找到已开启来源的会话目录"
                : $"近 1 分钟输入 {FormatCount(meter.InputTokensLastMinute)} token"
                    + (meter.WaitingAgents > 0 ? $"  ·  {meter.WaitingAgents} 个智能体等待日志" : "");
        NowAveragesText.Text = $"今日均速 (tok/s)   全程 {Rate(meter.AverageToday)}  ·  生成 {Rate(meter.GenerationAverageToday)}";
        ToolTip.SetTip(NowAveragesText, $"全程含首字等待。生成均速有 {meter.GenerationSamplesToday} 条有效样本，按生成时长加权。");
        NowPeakText.Text = meter.PeakToday is { } peak && meter.PeakAtMs is { } at
            ? $"今日实测峰值 {FormatRate(peak)} tok/s · {DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime:HH:mm}"
            : "今日实测峰值 —";

        static string Rate(double? value) => value.HasValue ? FormatRate(value.Value) : "–";
    }

    // 同一秒内多次刷新，或只有实测/估算其中一条线变化时，复用未变的样本和画面。
    private IReadOnlyList<double> ChartSamples(IReadOnlyList<double>? buckets, IReadOnlyList<double>? previous)
    {
        if (buckets is null) return [];
        var count = Math.Min(_liveChartSeconds, buckets.Count);
        var offset = buckets.Count - count;
        if (previous?.Count == count)
        {
            var i = 0;
            while (i < count && previous[i] == buckets[offset + i]) i++;
            if (i == count) return previous;
        }
        return offset == 0 ? buckets : buckets.TakeLast(count).ToArray();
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
            var sessions = source.Conversations.Where(HasActivity).ToArray();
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
                var children = session.Members.Count(m => m.Key != session.Key && HasActivity(m));
                Update(scope, session, label, children);
                if (children == 0 || !_expandedSessions.Contains(session.Key)) continue;

                var index = 0;
                foreach (var member in session.Members.Where(HasActivity).OrderByDescending(m => m.Key == session.Key))
                {
                    var name = member.Key == session.Key ? "主智能体" : $"子智能体 {++index}";
                    var detail = member.Key == session.Key ? member.Agent.Model : member.Agent.SessionTitle ?? member.Agent.Model;
                    if (!string.IsNullOrEmpty(detail)) name += $" · {detail}";
                    Update(new LiveScope(id, session.Key, member.Key), member, name);
                }
            }
        }

        foreach (var key in _liveRows.Keys.Where(k => !visible.Contains(k)).ToArray())
            _liveRows.Remove(key);
        while (NowSourcesPanel.Children.Count > visible.Count)
            NowSourcesPanel.Children.RemoveAt(visible.Count);
        return selectedName;

        void Update(LiveScope scope, LiveMeterFrame meter, string name, int childCount = 0)
        {
            if (scope == _liveScope) selectedName = name;
            var index = visible.Count;
            visible.Add(scope);
            if (!_liveRows.TryGetValue(scope, out var row))
                _liveRows[scope] = row = new LiveRow(this, scope);
            row.Update(this, scope, meter, name, childCount);
            var children = NowSourcesPanel.Children;
            if (index < children.Count && children[index] == row.Container) return;
            children.Remove(row.Container);
            children.Insert(index, row.Container);
        }
    }

    public void ApplyLiveColumns()
    {
        SetColumns(NowSourcesHeader);
        foreach (var row in _liveRows.Values) row.ApplyColumns();
    }

    private static void SetColumns(Grid grid)
    {
        var settings = App.Settings;
        Set(2, 62, settings.ShowLiveInputTpm);
        Set(3, 72, settings.ShowLiveOutputSpeed);
        Set(4, 66, settings.ShowLiveTodayOutput);
        Set(5, 70, settings.ShowLiveCacheHitRate);

        void Set(int column, int width, bool visible)
        {
            grid.ColumnDefinitions[column].Width = new GridLength(visible ? width : 0);
            grid.Children.First(c => Grid.GetColumn(c) == column).IsVisible = visible;
        }
    }

    private bool Expanded(LiveScope scope) => scope.Session is { } key
        ? _expandedSessions.Contains(key) : _expandedSources.Contains(scope.Source);

    private void Toggle(LiveScope scope)
    {
        if (scope.Session is { } key)
        {
            if (!_expandedSessions.Add(key))
            {
                _expandedSessions.Remove(key);
                if (_liveScope?.Session == key) _liveScope = scope;
            }
        }
        else if (!_expandedSources.Add(scope.Source))
        {
            _expandedSources.Remove(scope.Source);
            if (_liveScope?.Source == scope.Source) _liveScope = scope;
        }
        RenderNow();
    }

    private sealed class LiveRow
    {
        public Grid Container { get; } = new() { Height = 23, ColumnDefinitions = new("22,*") };
        private readonly Button _select = new() { Classes = { "liveRow" }, Height = 22 };
        private readonly Button? _toggle;
        private readonly Grid _grid = new() { ColumnDefinitions = new("13,*,0,0,0,0") };
        private readonly Ellipse _dot = new() { Width = 6, Height = 6, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _count = new() { FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _input = Number(), _speed = Number(), _today = Number(), _cache = Number();
        private LiveAgent? _tipAgent;
        private int _childCount;

        private static TextBlock Number() => new() { FontSize = 11, TextAlignment = TextAlignment.Right };
        public void ApplyColumns() => SetColumns(_grid);

        public LiveRow(MainWindow owner, LiveScope scope)
        {
            var isSource = scope.Session is null;
            Container.ColumnDefinitions[0].Width = new GridLength(isSource ? 22 : scope.Member is null ? 38 : 54);
            if (scope.Member is null)
            {
                _toggle = new Button
                {
                    Classes = { "liveRow" }, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Right,
                    Content = new TextBlock { FontSize = 13, TextAlignment = TextAlignment.Center }
                };
                _toggle.Click += (_, _) => owner.Toggle(scope);
                Container.Children.Add(_toggle);
            }

            _name.FontSize = isSource ? 12 : 11;
            if (!isSource) _dot.Width = _dot.Height = 4;
            var title = new Grid
            {
                ColumnDefinitions = new("*,Auto"), Margin = new Thickness(0, 0, 5, 0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            title.Children.Add(_name);
            title.Children.Add(_count);
            Grid.SetColumn(_count, 1);
            Control[] cells = [_dot, title, _input, _speed, _today, _cache];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i].VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(cells[i], i);
                _grid.Children.Add(cells[i]);
            }
            ApplyColumns();
            _select.Content = _grid;
            _select.Click += (_, _) =>
            {
                owner._liveScope = scope;
                owner._expandedSources.Add(scope.Source);
                owner.RenderNow();
            };
            Grid.SetColumn(_select, 1);
            Container.Children.Add(_select);
        }

        public void Update(MainWindow owner, LiveScope scope, LiveMeterFrame meter, string name, int childCount)
        {
            var active = owner._liveScope == scope;
            _select.Classes.Set("active", active);
            if (_toggle?.Content is TextBlock arrow)
            {
                _toggle.IsVisible = scope.Session is null || childCount > 0;
                var expanded = owner.Expanded(scope);
                arrow.Text = expanded ? "▾" : "▸";
                ToolTip.SetTip(_toggle, scope.Session is null
                    ? expanded ? "收起会话" : "展开会话"
                    : expanded ? "收起智能体明细" : "展开智能体明细");
                arrow.Foreground = owner.Brush("AppMutedBrush");
            }
            _dot.Fill = owner.Brush(scope.Session is null ? LiveSources.BrushKey(scope.Source)
                : meter.IsGenerating || meter.OutputSpeed > 0.05 ? "AppLiveStartBrush" : "AppSubtleBrush");
            if (meter is LiveSessionFrame session
                && (_tipAgent != session.Agent || _name.Text != name || _childCount != childCount))
            {
                _tipAgent = session.Agent;
                ToolTip.SetTip(_select, SessionTip(session, childCount > 0 ? $"{name} · 含 {childCount} 个子智能体" : name));
            }
            _name.Text = name;
            if (_childCount != childCount)
            {
                _childCount = childCount;
                _count.Text = childCount > 0 ? $" · {childCount} 个子智能体" : "";
            }
            _count.Foreground = owner.Brush("AppMutedBrush");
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
