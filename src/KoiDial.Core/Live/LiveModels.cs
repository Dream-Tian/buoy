namespace KoiDial.Live;

/// <summary>会话当前阶段。没有时间的陈旧状态由调用方结合 <see cref="LiveAgent.IsActive"/> 判定为空闲。</summary>
public enum LiveAgentPhase
{
    Idle,
    Generating,
    Tools
}

/// <summary>一条模型回应的最终使用量。时间均为 Unix 毫秒（UTC）。</summary>
/// <param name="Key">跨文件去重用的稳定键；同一键只应出现一次。</param>
/// <param name="SourceId">来源标识，见 <see cref="LiveSources.All"/>。</param>
/// <param name="AgentId">Reader 内部的会话文件身份，仅作关联，不用于显示。</param>
/// <param name="StartMs">请求开始时间；日志没有记录时为 null。</param>
/// <param name="InputTokens">总输入（Codex 已含缓存，DSH 为 inputTokens + cacheRead + cacheWrite）。</param>
/// <param name="CachedInputTokens">输入中命中缓存的部分，是 InputTokens 的子集。</param>
/// <param name="CacheWriteInputTokens">写入缓存的部分。</param>
/// <param name="FirstContentMs">观察到首段输出的时间；日志没有记录时为 null。</param>
/// <param name="Final">是否为最终 usage；false 的使用量仅计入总量，不计入实测速度。</param>
public sealed record LiveResponse(
    string Key,
    string SourceId,
    string AgentId,
    string? SessionId,
    string? Model,
    long? StartMs,
    long EndMs,
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningTokens,
    long? FirstContentMs,
    bool Final);

/// <summary>一个本机会话文件当下的状态。</summary>
public sealed record LiveAgent(
    string Id,
    string SourceId,
    string? SessionId,
    string? Model,
    LiveAgentPhase Phase,
    long? InFlightStartMs,
    long? LastLineMs,
    string? Project,
    bool IsSubagent)
{
    /// <summary>只在实时视图中补充的本地会话标题，不写入索引或同步文件。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SessionTitle { get; init; }

    /// <summary>来源明确记录的父会话 ID。没有可靠关系时保留为独立会话。</summary>
    public string? ParentSessionId { get; init; }
    internal LiveSessionKey Key => new(SourceId, Id, SessionId);

    /// <summary>超过 300 秒没有任何新行的阶段视为空闲（与 Agent Speed METRICS 6.7 一致）。</summary>
    public const long StaleMs = 300_000;

    /// <summary>此刻是否处于非空闲状态。传入的必须是同一个时钟域的 Unix 毫秒。</summary>
    public bool IsActive(long nowMs) =>
        Phase != LiveAgentPhase.Idle && LastLineMs is { } last && nowMs - last <= StaleMs;

    /// <summary>应用陈旧规则之后的阶段；只用于显示/计数，不写回 Reader 的状态。</summary>
    public LiveAgentPhase EffectivePhase(long nowMs) =>
        IsActive(nowMs) ? Phase : LiveAgentPhase.Idle;
}

/// <summary>一次读取的结果。列表都是一次性快照，可安全交给 UI；Reader 之后不会再改它们。</summary>
/// <param name="Responses">已过滤为「今日或最近 30 分钟」的响应，按 EndMs 升序、Key 序号排序。</param>
/// <param name="Agents">当前追踪到的会话（含空闲），按 SourceId、Id 排序。</param>
public sealed record LiveReadResult(
    IReadOnlyList<LiveResponse> Responses,
    IReadOnlyList<LiveAgent> Agents,
    IReadOnlyList<LiveSourceStatus> Sources);

/// <summary>来源的发现/读取状态，供设置页或空状态提示使用。</summary>
public sealed record LiveSourceStatus(
    string SourceId,
    bool Enabled,
    bool RootExists,
    int FileCount,
    int ResponseCount,
    int AgentCount,
    long MalformedLines);

/// <summary>支持的本机会话来源。</summary>
public static class LiveSources
{
    public const string Codex = "codex";
    public const string Dsh = "dsh";
    public const string Claude = "claude";
    public const string Gemini = "gemini";
    public const string OpenCode = "opencode";
    public const string Kimi = "kimi";
    public const string Grok = "grok";
    public const string Pi = "pi";
    public const string Omp = "omp";
    public const string CodeBuddy = "codebuddy";
    public const string Qoder = "qoder";
    public const string CommandCode = "commandcode";
    public const string WorkBuddy = "workbuddy";
    public const string WorkBuddyAi = "workbuddy-ai";
    public const string Antigravity = "antigravity";
    public const string ZCode = "zcode";

    /// <summary>固定的来源顺序，UI 可以依赖它。</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Codex, Dsh, Claude, Gemini, OpenCode, Kimi, Grok, Pi, Omp, CodeBuddy, Qoder, CommandCode,
        WorkBuddy, WorkBuddyAi, Antigravity, ZCode
    ];

    /// <summary>来源的显示名、固定配色槽和设置页的路径提示。Core 不依赖 UI，只给出资源键。</summary>
    public static IReadOnlyList<LiveSourceInfo> Catalog { get; } =
    [
        new(Codex, "Codex", "AppLiveStartBrush", "~/.codex/sessions、archived_sessions（含 .zst）"),
        new(Dsh, "DSH", "AppVioletBrush", "~/.dsh/sessions"),
        new(Claude, "Claude Code", "AppOrangeBrush", "~/.claude/projects（含 Claude Desktop 的 Code 会话）"),
        new(Gemini, "Gemini CLI", "AppBlueBrush", "~/.gemini/tmp/*/chats/*.jsonl"),
        new(OpenCode, "OpenCode", "AppAccentBrush", "~/.local/share/opencode/opencode.db"),
        new(Kimi, "Kimi Code CLI", "AppCyanBrush", "~/.kimi-code/sessions/*/*/agents/*/wire.jsonl"),
        new(Grok, "Grok Build", "AppPinkBrush", "~/.grok/sessions/*/*/updates.jsonl"),
        new(Pi, "Pi", "AppYellowBrush", "~/.pi/agent/sessions"),
        new(Omp, "omp", "AppLimeBrush", "~/.omp/agent/sessions（含 profiles）"),
        new(CodeBuddy, "CodeBuddy Code", "AppIndigoBrush", "~/.codebuddy/projects"),
        new(Qoder, "Qoder CLI", "AppTealBrush", "~/.qoder/projects、~/.qoder-cn/projects"),
        new(CommandCode, "Command Code", "AppBrownBrush", "~/.commandcode/projects"),
        new(WorkBuddy, "WorkBuddy", "AppCoralBrush", "国内版 · ~/.workbuddy/projects"),
        new(WorkBuddyAi, "WorkBuddy AI", "AppLiveEndBrush", "国际版 · ~/.workbuddy-ai/projects"),
        new(Antigravity, "Antigravity", "AppOrchidBrush", "桌面版、IDE 和 CLI · ~/.gemini/antigravity*/conversations"),
        new(ZCode, "ZCode", "AppCobaltBrush", "~/.zcode/cli/db/db.sqlite（$ZCODE_DATA_BASE_DIR）")
    ];

    public static string DisplayName(string? sourceId)
    {
        var id = sourceId?.ToLowerInvariant();
        foreach (var item in Catalog)
        {
            if (item.Id == id)
            {
                return item.DisplayName;
            }
        }

        return sourceId ?? string.Empty;
    }

    public static string BrushKey(string? sourceId)
    {
        var id = sourceId?.ToLowerInvariant();
        foreach (var item in Catalog)
        {
            if (item.Id == id)
            {
                return item.BrushKey;
            }
        }

        return "AppMutedBrush";
    }

    /// <summary>未知 id 返回 false；设置文件的旧值和手工改坏的值都按未知处理。</summary>
    public static bool IsKnown(string? sourceId)
    {
        var id = sourceId?.ToLowerInvariant();
        return id is not null && Catalog.Any(item => item.Id == id);
    }

    /// <summary>旧版 Bool API 的语义：只包含 Codex / DSH 这两个当时的来源。</summary>
    public static string[] LegacySelection(bool codexEnabled, bool dshEnabled) =>
        All.Where(id => id == Codex ? codexEnabled : id == Dsh && dshEnabled).ToArray();

    public static string Normalize(string? sourceId) => sourceId?.ToLowerInvariant() ?? string.Empty;
}

/// <summary>一个实时来源的展示信息。<see cref="BrushKey"/> 是 App 资源字典里的画刷键。</summary>
public sealed record LiveSourceInfo(string Id, string DisplayName, string BrushKey, string LocationHint);

/// <summary>本地日界线的唯一实现，Reader 和 UI 用同一个起点才不会差一小时。</summary>
public static class LiveTime
{
    public static long LocalDayStartMs(long nowMs)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTimeOffset.FromUnixTimeMilliseconds(nowMs).UtcDateTime, TimeZoneInfo.Local);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        return new DateTimeOffset(local.Date, offset).ToUnixTimeMilliseconds();
    }
}

/// <summary>总览、来源和会话使用完全相同的测速口径。数组从旧到新，每桶一秒。</summary>
public record LiveMeterFrame
{
    /// <summary>最近 3 秒合计输出 tok/s，含估算。输入单独按使用量记录时间统计。</summary>
    public double OutputSpeed { get; init; }
    public double EstimatedShare { get; init; }
    public long InputTokensLastMinute { get; init; }
    public long OutputTokensToday { get; init; }
    public long InputTokensToday { get; init; }
    /// <summary>今日输入（含缓存）中命中缓存读取的部分。</summary>
    public long CachedInputTokensToday { get; init; }
    /// <summary>今日缓存命中率：缓存读取输入 / 全部输入；今日无输入时为 null。</summary>
    public double? CacheHitRateToday =>
        InputTokensToday > 0
            ? Math.Clamp(CachedInputTokensToday, 0, InputTokensToday) / (double)InputTokensToday
            : null;
    public long RequestsToday { get; init; }
    /// <summary>全程均速 = 实测总输出 / 请求总耗时，包含首字等待。</summary>
    public double? AverageToday { get; init; }
    /// <summary>仅含有可靠首段输出时间的样本，按生成时长加权。</summary>
    public double? GenerationAverageToday { get; init; }
    public int GenerationSamplesToday { get; init; }
    /// <summary>仅由今日已完成的实测响应计算，时间为最佳 3 秒窗口的右端点。</summary>
    public double? PeakToday { get; init; }
    public long? PeakAtMs { get; init; }
    public int GeneratingAgents { get; init; }
    public int ToolAgents { get; init; }
    public int WaitingAgents { get; init; }
    public bool IsGenerating => GeneratingAgents > 0;
    public long BucketStartMs { get; init; }
    public IReadOnlyList<double> MeasuredOutputBuckets { get; init; } = [];
    public IReadOnlyList<double> EstimatedOutputBuckets { get; init; } = [];
}

public sealed record LiveSpeedFrame : LiveMeterFrame
{
    public long NowMs { get; }
    public long TodayStartMs { get; }
    public IReadOnlyList<LiveSourceFrame> Sources { get; }

    internal LiveSpeedFrame(LiveMeterFrame meter, long nowMs, long todayStartMs,
        IReadOnlyList<LiveSourceFrame> sources) : base(meter) =>
        (NowMs, TodayStartMs, Sources) = (nowMs, todayStartMs, sources);
}

public sealed record LiveSourceFrame : LiveMeterFrame
{
    public string SourceId { get; }
    /// <summary>每个智能体一条，保持原有的平铺查询口径。</summary>
    public IReadOnlyList<LiveSessionFrame> Sessions { get; }
    /// <summary>按主会话聚合，未关联的会话单独列出。每个智能体只计入一行。</summary>
    public IReadOnlyList<LiveSessionFrame> Conversations { get; }

    internal LiveSourceFrame(LiveMeterFrame meter, string sourceId,
        IReadOnlyList<LiveSessionFrame> sessions, IReadOnlyList<LiveSessionFrame>? conversations) : base(meter) =>
        (SourceId, Sessions, Conversations) = (sourceId, sessions, conversations ?? sessions);
}

public sealed record LiveSessionFrame : LiveMeterFrame
{
    public LiveAgent Agent { get; }
    /// <summary>聚合行中的原始智能体，含主智能体本身。单独的会话没有成员。</summary>
    public IReadOnlyList<LiveSessionFrame> Members { get; }
    internal LiveSessionFrame(LiveMeterFrame meter, LiveAgent agent,
        IReadOnlyList<LiveSessionFrame>? members = null) : base(meter) =>
        (Agent, Members) = (agent, members ?? []);
    public LiveSessionKey Key => Agent.Key;
}

/// <summary>同一日志文件中的不同会话、主会话和子会话各自独立。内部标识不得直接用于展示。</summary>
public readonly record struct LiveSessionKey(string SourceId, string AgentId, string? SessionId);
