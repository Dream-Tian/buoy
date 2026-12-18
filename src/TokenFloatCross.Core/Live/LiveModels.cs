namespace Buoy.Live;

/// <summary>会话当前阶段。没有时间的陈旧状态由调用方结合 <see cref="LiveAgent.IsActive"/> 判定为空闲。</summary>
public enum LiveAgentPhase
{
    Idle,
    Generating,
    Tools
}

/// <summary>一条模型回应的最终使用量。时间均为 Unix 毫秒（UTC）。</summary>
/// <param name="Key">跨文件去重用的稳定键；同一键只应出现一次。</param>
/// <param name="SourceId"><c>codex</c> 或 <c>dsh</c>。</param>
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

/// <summary>一段 1 秒桶序列（tokens/s，oldest→newest）；字段含义见 <see cref="LiveSpeedFrame"/>。</summary>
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

    /// <summary>固定的来源顺序，UI 可以依赖它。</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Codex, Dsh, Claude, Gemini, OpenCode, Kimi, Grok, Pi, Omp, CodeBuddy, Qoder, CommandCode
    ];

    /// <summary>来源的显示名、固定配色槽和设置页的路径提示。Core 不依赖 UI，只给出资源键。</summary>
    public static IReadOnlyList<LiveSourceInfo> Catalog { get; } =
    [
        new(Codex, "Codex", "AppLiveStartBrush", "~/.codex/sessions、archived_sessions（含 .zst）"),
        new(Dsh, "DSH（DeepSeek Harness）", "AppVioletBrush", "~/.dsh/sessions"),
        new(Claude, "Claude Code", "AppOrangeBrush", "~/.claude/projects（含 Claude Desktop 的 Code 会话）"),
        new(Gemini, "Gemini CLI", "AppBlueBrush", "~/.gemini/tmp/*/chats/*.jsonl"),
        new(OpenCode, "OpenCode", "AppAccentBrush", "~/.local/share/opencode/opencode.db"),
        new(Kimi, "Kimi Code CLI", "AppCyanBrush", "~/.kimi-code/sessions/*/*/agents/*/wire.jsonl"),
        new(Grok, "Grok Build", "AppPinkBrush", "~/.grok/sessions/*/*/updates.jsonl"),
        new(Pi, "Pi", "AppYellowBrush", "~/.pi/agent/sessions"),
        new(Omp, "omp", "AppLimeBrush", "~/.omp/agent/sessions（含 profiles）"),
        new(CodeBuddy, "CodeBuddy Code", "AppIndigoBrush", "~/.codebuddy/projects"),
        new(Qoder, "Qoder CLI", "AppTealBrush", "~/.qoder/projects、~/.qoder-cn/projects"),
        new(CommandCode, "Command Code", "AppBrownBrush", "~/.commandcode/projects")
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

/// <summary>实时速度引擎在某一时刻输出的一帧。数组长度恒为 300。</summary>
/// <param name="OutputSpeed">3 秒窗口内的输出速度（tok/s），含估算部分。</param>
/// <param name="EstimatedShare">估算贡献占 (实测 + 估算) 的比例，0..1；无速度时为 0。</param>
/// <param name="AverageToday">今日实测回应的 Σoutput/Σduration；没有实测回应时为 null。</param>
/// <param name="PeakToday">今日逐秒实测桶的 3 秒滑动平均峰值，与运行期观察到的 live 峰值取大；没有时为 null。</param>
/// <param name="PeakAtMs">峰值时间（窗口最后一秒的结束时刻，或观察到的 live 峰值时刻）。</param>
/// <param name="BucketStartMs">最老一个 1 秒桶的起点（整秒 UNIX 毫秒）；最后一桶是 nowMs 所在秒。</param>
/// <param name="MeasuredOutputBuckets">实测部分按响应区间均摊到每 1 秒桶后的 tokens/s（桶长 1 秒，数值上等于 token 数）。</param>
/// <param name="EstimatedOutputBuckets">进行中估算（含未收尾回应估算）按时间摊入的 tokens/s。</param>
/// <param name="Sources">固定按 <see cref="LiveSources.All"/> 顺序给出 codex、dsh 两项。</param>
public sealed record LiveSpeedFrame(
    long NowMs,
    long TodayStartMs,
    double OutputSpeed,
    double EstimatedShare,
    long OutputTokensToday,
    long InputTokensToday,
    long RequestsToday,
    double? AverageToday,
    double? PeakToday,
    long? PeakAtMs,
    int GeneratingAgents,
    int ToolAgents,
    bool IsGenerating,
    long BucketStartMs,
    IReadOnlyList<double> MeasuredOutputBuckets,
    IReadOnlyList<double> EstimatedOutputBuckets,
    IReadOnlyList<LiveSourceFrame> Sources);

/// <summary>单个来源的实时值、今日汇总与 300 秒桶；字段含义与 <see cref="LiveSpeedFrame"/> 相同。</summary>
public sealed record LiveSourceFrame(
    string SourceId,
    double OutputSpeed,
    double EstimatedShare,
    long OutputTokensToday,
    long InputTokensToday,
    long RequestsToday,
    double? AverageToday,
    double? PeakToday,
    long? PeakAtMs,
    int GeneratingAgents,
    int ToolAgents,
    long BucketStartMs,
    IReadOnlyList<double> MeasuredOutputBuckets,
    IReadOnlyList<double> EstimatedOutputBuckets)
{
    public bool IsGenerating => GeneratingAgents > 0;
}
