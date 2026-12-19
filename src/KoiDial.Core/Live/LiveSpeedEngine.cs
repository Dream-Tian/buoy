namespace KoiDial.Live;

/// <summary>
/// 单线程使用。按来源和会话隔离参考样本；只在快照、日界线或可见响应发生变化时重建今日统计。
/// </summary>
public sealed class LiveSpeedEngine
{
    public const long WindowMs = 3_000;
    public const int HistorySeconds = 300;
    public const long RecentWindowMs = 10 * 60_000;
    public const long FallbackWindowMs = 30 * 60_000; // Reader 跨午夜保留的日志范围
    public const long MaxIntervalMs = 15 * 60_000;
    public const long MinDurationMs = 500;
    public const int RecentCount = 3;
    public const long FadeAfterMs = 10_000;
    public const long WaitAfterMs = 30_000;

    private Snapshot? _snapshot;

    public void Reset() => _snapshot = null;

    public LiveSpeedFrame Compute(IReadOnlyList<LiveResponse> responses, IReadOnlyList<LiveAgent> agents,
        long nowMs, long todayStartMs)
    {
        ArgumentNullException.ThrowIfNull(responses);
        ArgumentNullException.ThrowIfNull(agents);

        if (_snapshot is null || !_snapshot.Matches(responses, nowMs, todayStartMs))
            _snapshot = new Snapshot(responses, nowMs, todayStartMs);

        _snapshot.MapConversations(agents);
        var total = new Meter(nowMs);
        var sources = new Dictionary<string, Meter>();
        var sessions = new Dictionary<string, List<LiveSessionFrame>>();
        var groups = new Dictionary<LiveSessionKey, (Meter Meter, List<LiveSessionFrame> Members)>();
        var seen = new HashSet<LiveSessionKey>();
        foreach (var agent in agents)
        {
            var id = LiveSources.Normalize(agent.SourceId);
            var key = new LiveSessionKey(id, agent.Id, agent.SessionId);
            if (!seen.Add(key)) continue;
            var data = _snapshot.Sessions.GetValueOrDefault(key);
            if (data is null && !agent.IsActive(nowMs)) continue;
            AddSession(agent.SourceId == id ? agent : agent with { SourceId = id }, data);
        }

        // 已完成的会话可能没有对应的实时状态，仍要能查看它的用量和曲线。
        foreach (var (key, data) in _snapshot.Sessions)
        {
            if (seen.Contains(key)) continue;
            var last = data.Responses[0];
            AddSession(new LiveAgent(key.AgentId, key.SourceId, key.SessionId, last.Model,
                LiveAgentPhase.Idle, null, last.EndMs, null, false), data);
        }

        var frames = LiveSources.All.Select(id =>
        {
            var rows = sessions.GetValueOrDefault(id) ?? [];
            return new LiveSourceFrame(
                (sources.GetValueOrDefault(id) ?? new Meter(nowMs)).Build(_snapshot.Sources.GetValueOrDefault(id)),
                id, rows, Conversations(rows));
        }).ToArray();
        return new LiveSpeedFrame(total.Build(_snapshot.Total), nowMs, todayStartMs, frames);

        void AddSession(LiveAgent agent, SessionData? data)
        {
            var id = agent.SourceId;
            var meter = new Meter(nowMs);
            meter.Read(agent, data?.Responses ?? []);
            if (!sources.TryGetValue(id, out var source))
            {
                sources[id] = source = new Meter(nowMs);
                sessions[id] = [];
            }

            var frame = new LiveSessionFrame(meter.Build(data?.Day), agent);
            sessions[id].Add(frame);
            source.Merge(meter);
            total.Merge(meter);
            if (_snapshot.Roots.TryGetValue(frame.Key, out var root))
            {
                if (!groups.TryGetValue(root.Key, out var group))
                    groups[root.Key] = group = (new Meter(nowMs), []);
                group.Meter.Merge(meter);
                group.Members.Add(frame);
            }
        }

        IReadOnlyList<LiveSessionFrame>? Conversations(List<LiveSessionFrame> rows)
        {
            if (groups.Count == 0 || rows.Count == 0) return null;
            var result = new List<LiveSessionFrame>();
            foreach (var row in rows)
            {
                if (!_snapshot.Roots.TryGetValue(row.Key, out var root))
                {
                    result.Add(row);
                    continue;
                }

                var group = groups[root.Key];
                if (!ReferenceEquals(group.Members[0], row)) continue;
                result.Add(group.Members.Count == 1 && row.Key == root.Key ? row :
                    new LiveSessionFrame(group.Meter.Build(_snapshot.GroupDays.GetValueOrDefault(root.Key)),
                        root, group.Members));
            }
            return result;
        }
    }

    private sealed record SessionData(LiveResponse[] Responses, LiveMeterFrame Day);

    private sealed class Snapshot
    {
        private readonly LiveResponse[] _responses;
        private readonly long _dayStart, _builtAt;
        private readonly long _nextEnd = long.MaxValue;
        public LiveMeterFrame Total { get; }
        public Dictionary<string, LiveMeterFrame> Sources { get; }
        public Dictionary<LiveSessionKey, SessionData> Sessions { get; } = new();
        private LiveAgent[]? _agents;
        public Dictionary<LiveSessionKey, LiveAgent> Roots { get; } = new();
        public Dictionary<LiveSessionKey, LiveMeterFrame> GroupDays { get; } = new();

        // 只沿同一来源的明确父 ID 向上查找。项目名、时间相近或同名都不能证明是同一次会话。
        public void MapConversations(IReadOnlyList<LiveAgent> agents)
        {
            if (_agents is not null && _agents.SequenceEqual(agents)) return;
            _agents = agents.ToArray();
            Roots.Clear();
            GroupDays.Clear();
            if (!agents.Any(a => a.ParentSessionId is { Length: > 0 })) return;

            var byId = new Dictionary<(string Source, string Id), LiveAgent?>();
            foreach (var agent in agents)
            {
                if (agent.SessionId is not { Length: > 0 } id) continue;
                var source = LiveSources.Normalize(agent.SourceId);
                var key = (source, id);
                // 有多个不同文件声称是同一父会话时，避免猜测。
                var normalized = source == agent.SourceId ? agent : agent with { SourceId = source };
                if (!byId.TryAdd(key, normalized) && byId[key]?.Key != normalized.Key) byId[key] = null;
            }

            foreach (var agent in agents)
            {
                if (agent.ParentSessionId is not { Length: > 0 }) continue;
                var source = LiveSources.Normalize(agent.SourceId);
                LiveAgent? root = agent;
                var visited = new HashSet<LiveSessionKey>();
                while (root?.ParentSessionId is { Length: > 0 } parent)
                {
                    if (!visited.Add(root.Key)) { root = null; break; }
                    root = byId.GetValueOrDefault((source, parent));
                }
                if (root is null) continue;
                Roots[agent.Key with { SourceId = source }] = root;
                Roots[root.Key] = root;
            }

            // 并发峰值要对合并后的请求时间区间重新求滑窗，不能相加各自峰值或平均各自的命中率。
            foreach (var group in Roots.GroupBy(pair => pair.Value.Key))
            {
                var day = new DayStats();
                foreach (var (key, _) in group)
                {
                    if (!Sessions.TryGetValue(key, out var data)) continue;
                    foreach (var response in data.Responses)
                    {
                        if (response.EndMs < _dayStart) break;
                        day.Add(response, _dayStart);
                    }
                }
                GroupDays[group.Key] = day.Build();
            }
        }

        public bool Matches(IReadOnlyList<LiveResponse> responses, long now, long dayStart) =>
            _dayStart == dayStart && now >= _builtAt && now < _nextEnd
            && _responses.Length == responses.Count && _responses.SequenceEqual(responses);

        public Snapshot(IReadOnlyList<LiveResponse> responses, long now, long dayStart)
        {
            _builtAt = now;
            _dayStart = dayStart;
            _responses = responses.ToArray();
            var seen = new HashSet<(string Source, string Key)>();
            var grouped = new Dictionary<LiveSessionKey, List<LiveResponse>>();
            foreach (var r in _responses)
            {
                var source = LiveSources.Normalize(r.SourceId);
                if (string.IsNullOrEmpty(r.Key) || !seen.Add((source, r.Key))) continue;
                if (r.EndMs > now)
                {
                    _nextEnd = Math.Min(_nextEnd, r.EndMs);
                    continue;
                }

                var key = new LiveSessionKey(source, r.AgentId, r.SessionId);
                if (!grouped.TryGetValue(key, out var list)) grouped[key] = list = [];
                list.Add(r);
            }

            var total = new DayStats();
            var sources = new Dictionary<string, DayStats>();
            foreach (var (key, list) in grouped)
            {
                if (!sources.TryGetValue(key.SourceId, out var source))
                    sources[key.SourceId] = source = new DayStats();
                var session = new DayStats();
                var ordered = list.OrderByDescending(r => r.EndMs).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();
                foreach (var r in ordered)
                {
                    if (r.EndMs < dayStart) break;
                    session.Add(r, dayStart);
                    source.Add(r, dayStart);
                    total.Add(r, dayStart);
                }
                Sessions.Add(key, new SessionData(ordered, session.Build()));
            }
            Sources = sources.ToDictionary(pair => pair.Key, pair => pair.Value.Build());
            Total = total.Build();
        }
    }

    private sealed class DayStats
    {
        private long _input, _cachedInput, _output, _requests;
        private double _measured, _duration, _generated, _generationDuration;
        private int _generationSamples;
        private readonly Dictionary<long, double> _slopeChanges = new();
        private long _lastEnd = long.MinValue;

        public void Add(LiveResponse r, long dayStart)
        {
            var output = NonNegative(r.OutputTokens);
            var input = NonNegative(r.InputTokens);
            _output = LiveJson.AddSaturating(_output, output);
            _input = LiveJson.AddSaturating(_input, input);
            _cachedInput = LiveJson.AddSaturating(_cachedInput,
                Math.Min(NonNegative(r.CachedInputTokens), input));
            _requests++;
            if (!r.Final || !TryGetSpeedInterval(r, out var start, out var duration)) return;

            _measured += output;
            _duration += duration;
            // 日志可能只在结束时补记首段，不能把这种时间戳当作真实生成区间。
            if (r.FirstContentMs is { } first && first >= r.StartMs && first <= r.EndMs - MinDurationMs)
            {
                _generated += output;
                _generationDuration += r.EndMs - first;
                _generationSamples++;
            }

            if (output == 0) return;
            _lastEnd = Math.Max(_lastEnd, r.EndMs);
            var rate = (double)output / duration;
            start = Math.Max(start, dayStart);
            // 滑窗内 token 数是分段线性函数。仅在区间端点进入或离开窗口时改变斜率，
            // 可精确覆盖跨整秒的峰值，也无需给每个会话分配一整天的秒桶。
            Change(start, rate);
            Change(r.EndMs, -rate);
            Change(start + WindowMs, -rate);
            Change(r.EndMs + WindowMs, rate);
        }

        private void Change(long at, double delta) =>
            _slopeChanges[at] = _slopeChanges.GetValueOrDefault(at) + delta;

        public LiveMeterFrame Build()
        {
            double slope = 0, tokens = 0, best = 0;
            long previous = 0;
            long? peakAt = null;
            foreach (var (time, delta) in _slopeChanges.OrderBy(item => item.Key))
            {
                if (time > _lastEnd) break;
                tokens += slope * (time - previous);
                // 消除速率相抵后的浮点残差，等高峰值取最早时刻。
                if (tokens > best + 1e-9)
                {
                    best = tokens;
                    peakAt = time;
                }
                slope += delta;
                if (Math.Abs(slope) < 1e-12) slope = 0;
                previous = time;
            }

            return new LiveMeterFrame
            {
                InputTokensToday = _input, CachedInputTokensToday = _cachedInput,
                OutputTokensToday = _output, RequestsToday = _requests,
                AverageToday = _duration > 0 ? _measured * 1000 / _duration : null,
                GenerationAverageToday = _generationDuration > 0 ? _generated * 1000 / _generationDuration : null,
                GenerationSamplesToday = _generationSamples,
                PeakToday = peakAt.HasValue ? best * 1000 / WindowMs : null, PeakAtMs = peakAt
            };
        }
    }

    private sealed class Meter(long now)
    {
        private static readonly IReadOnlyList<double> Empty = Array.AsReadOnly(new double[HistorySeconds]);
        private readonly long _bucketStart = (FloorDiv(now, 1000) - HistorySeconds + 1) * 1000;
        private double[]? _measured, _estimated;
        private double _measuredTokens, _estimatedTokens;
        private long _input;
        private int _generating, _tools, _waiting;

        public void Read(LiveAgent agent, LiveResponse[] newestFirst)
        {
            foreach (var r in newestFirst)
            {
                if (r.EndMs <= _bucketStart) break;
                if (r.EndMs > now - 60_000)
                    _input = LiveJson.AddSaturating(_input, NonNegative(r.InputTokens));
                if (!TryGetSpeedInterval(r, out var start, out var duration)) continue;

                var rate = r.Final ? (double)NonNegative(r.OutputTokens) / duration
                    : Reference(newestFirst, r.Model, r.EndMs);
                AddInterval(start, r.EndMs, rate, !r.Final);
            }

            var phase = agent.EffectivePhase(now);
            if (phase == LiveAgentPhase.Tools) _tools++;
            if (phase != LiveAgentPhase.Generating || agent.LastLineMs is not { } last || last > now) return;
            var silence = now - last;
            if (silence >= WaitAfterMs)
            {
                _waiting++;
                return;
            }

            _generating++;
            if (agent.InFlightStartMs is not { } pending || pending > now) return;
            if (newestFirst.Length > 0) pending = Math.Max(pending, newestFirst[0].EndMs);
            var confidence = Math.Min(1, (double)(WaitAfterMs - silence) / (WaitAfterMs - FadeAfterMs));
            AddInterval(pending, now, Reference(newestFirst, agent.Model, now) * confidence, true);
        }

        // 仅在本会话、同模型内取最近的实测响应。返回 token/ms；缺少证据时不推测。
        private static double Reference(LiveResponse[] newestFirst, string? model, long at)
        {
            if (string.IsNullOrWhiteSpace(model)) return 0;
            double tokens = 0, elapsed = 0;
            var count = 0;
            foreach (var r in newestFirst)
            {
                if (r.EndMs < at - RecentWindowMs) break;
                if (r.EndMs > at || !r.Final || !string.Equals(model, r.Model, StringComparison.Ordinal)
                    || !TryGetSpeedInterval(r, out _, out var duration)) continue;
                tokens += NonNegative(r.OutputTokens);
                elapsed += duration;
                if (++count == RecentCount) break;
            }
            return elapsed > 0 ? tokens / elapsed : 0;
        }

        private void AddInterval(long start, long end, double rate, bool estimate)
        {
            start = Math.Max(_bucketStart, start);
            if (rate <= 0 || start >= end) return;
            var tokens = rate * Overlap(start, end, now - WindowMs, now);
            if (estimate) _estimatedTokens += tokens;
            else _measuredTokens += tokens;
            var buckets = estimate ? _estimated ??= new double[HistorySeconds] : _measured ??= new double[HistorySeconds];
            for (var at = start; at < end;)
            {
                var index = (int)((at - _bucketStart) / 1000);
                var until = Math.Min(end, _bucketStart + (index + 1) * 1000);
                buckets[index] += rate * (until - at);
                at = until;
            }
        }

        public void Merge(Meter session)
        {
            _input = LiveJson.AddSaturating(_input, session._input);
            _generating += session._generating;
            _tools += session._tools;
            _waiting += session._waiting;
            _measuredTokens += session._measuredTokens;
            _estimatedTokens += session._estimatedTokens;
            Add(ref _measured, session._measured);
            Add(ref _estimated, session._estimated);

            static void Add(ref double[]? target, double[]? values)
            {
                if (values is null) return;
                target ??= new double[HistorySeconds];
                for (var i = 0; i < values.Length; i++) target[i] += values[i];
            }
        }

        public LiveMeterFrame Build(LiveMeterFrame? day)
        {
            var tokens = _measuredTokens + _estimatedTokens;
            return (day ?? new LiveMeterFrame()) with
            {
                OutputSpeed = tokens * 1000 / WindowMs,
                EstimatedShare = tokens > 0 ? _estimatedTokens / tokens : 0,
                InputTokensLastMinute = _input,
                GeneratingAgents = _generating, ToolAgents = _tools, WaitingAgents = _waiting,
                BucketStartMs = _bucketStart,
                MeasuredOutputBuckets = _measured ?? Empty,
                EstimatedOutputBuckets = _estimated ?? Empty
            };
        }
    }

    /// <summary>有效测速区间（3.3）：start 非空、end≥start、跨度≤15 分钟；不足 500ms 按 500ms 计。</summary>
    public static bool TryGetSpeedInterval(LiveResponse response, out long effectiveStartMs, out long durationMs)
    {
        effectiveStartMs = 0;
        durationMs = 0;
        if (response.StartMs is not { } start || response.EndMs < start)
        {
            return false;
        }

        if (start < response.EndMs - MaxIntervalMs)
        {
            return false;
        }

        effectiveStartMs = response.EndMs - start < MinDurationMs ? response.EndMs - MinDurationMs : start;
        durationMs = response.EndMs - effectiveStartMs;
        return durationMs > 0;
    }

    public static long Overlap(long aStart, long aEnd, long bStart, long bEnd) =>
        Math.Max(0, Math.Min(aEnd, bEnd) - Math.Max(aStart, bStart));

    public static long FloorDiv(long value, long divisor)
    {
        var quotient = value / divisor;
        return value % divisor != 0 && (value < 0) != (divisor < 0) ? quotient - 1 : quotient;
    }

    private static long NonNegative(long value) => Math.Max(0, value);
}
