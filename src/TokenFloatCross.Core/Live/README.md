# Buoy.Live — 实时速度 Core API

`Buoy.Live` 只做本地只读：读取 Codex / DSH 本机会话 → 计算 3 秒实时速度、今日汇总与
300 秒曲线；`HistoryLogReader` 还负责为 `Buoy.History` 的全量回填提供历史读取。
不依赖 Avalonia，不读对话内容，不写磁盘。

## 最小用法

```csharp
using Buoy.Live;

var reader = new LiveSessionReader();   // 默认 $CODEX_HOME|~/.codex、$DSH_HOME|~/.dsh
var engine = new LiveSpeedEngine();     // 每个窗口一个实例

var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var result = await reader.RefreshAsync(nowMs, codexEnabled: true, dshEnabled: true);
var frame = engine.Compute(result.Responses, result.Agents, nowMs, LiveTime.LocalDayStartMs(nowMs));
```

- `RefreshAsync` 在 thread pool 上做文件 I/O，内部用信号量串行化；同一时刻保留一个未完成的调用即可（UI 0.5 s 定时器）。
- `Compute` 同步、无 I/O；同一个 `LiveSpeedEngine` 不要并发调用。它只保存「今日运行期 live 峰值」，
  切换 `todayStartMs` 自动重置，也可调用 `Reset()`。
- 用 `LiveTime.LocalDayStartMs(nowMs)` 算本地零点；不要用 `DateTimeOffset.Now.Offset` 拼零点（DST 日可能差一小时）。
- 返回的 `IReadOnlyList` 都是一次性快照（数组）。

## 类型与字段

```csharp
public sealed class LiveSessionReader {
    public LiveSessionReader(string? codexHome = null, string? dshHome = null);
    public Task<LiveReadResult> RefreshAsync(long nowMs, bool codexEnabled, bool dshEnabled,
                                             CancellationToken cancellationToken = default);
}

public sealed record LiveReadResult(
    IReadOnlyList<LiveResponse> Responses, IReadOnlyList<LiveAgent> Agents,
    IReadOnlyList<LiveSourceStatus> Sources);

public sealed record LiveSourceStatus(
    string SourceId, bool Enabled, bool RootExists, int FileCount,
    int ResponseCount, int AgentCount, long MalformedLines);

public enum LiveAgentPhase { Idle, Generating, Tools }

public sealed record LiveResponse(
    string Key, string SourceId, string AgentId, string? SessionId, string? Model,
    long? StartMs, long EndMs, long InputTokens, long CachedInputTokens,
    long CacheWriteInputTokens, long OutputTokens, long ReasoningTokens,
    long? FirstContentMs, bool Final);

public sealed record LiveAgent(
    string Id, string SourceId, string? SessionId, string? Model, LiveAgentPhase Phase,
    long? InFlightStartMs, long? LastLineMs, string? Project, bool IsSubagent) {
    public const long StaleMs = 300_000;
    public bool IsActive(long nowMs);                 // Phase != Idle && now-last <= 300s
    public LiveAgentPhase EffectivePhase(long nowMs); // 过期阶段显示为 Idle
}

public sealed class LiveSpeedEngine {
    public LiveSpeedEngine();
    public LiveSpeedFrame Compute(IReadOnlyList<LiveResponse> responses,
        IReadOnlyList<LiveAgent> agents, long nowMs, long todayStartMs);
    public void Reset();
}

public sealed record LiveSpeedFrame(
    long NowMs, long TodayStartMs, double OutputSpeed, double EstimatedShare,
    long OutputTokensToday, long InputTokensToday, long RequestsToday,
    double? AverageToday, double? PeakToday, long? PeakAtMs,
    int GeneratingAgents, int ToolAgents, bool IsGenerating, long BucketStartMs,
    IReadOnlyList<double> MeasuredOutputBuckets, IReadOnlyList<double> EstimatedOutputBuckets,
    IReadOnlyList<LiveSourceFrame> Sources);

public sealed record LiveSourceFrame(
    string SourceId, double OutputSpeed, double EstimatedShare,
    long OutputTokensToday, long InputTokensToday, long RequestsToday,
    double? AverageToday, double? PeakToday, long? PeakAtMs,
    int GeneratingAgents, int ToolAgents, long BucketStartMs,
    IReadOnlyList<double> MeasuredOutputBuckets, IReadOnlyList<double> EstimatedOutputBuckets);
```

- `Sources` 固定顺序 `codex`, `dsh`；没有数据的来源也要给零值，`AverageToday` / `PeakToday` / `PeakAtMs` 为 `null`。
- `BucketStartMs` 是 300 个 1 秒桶中最老一桶的起点（整秒 Unix ms），最后一个是 `nowMs / 1000` 所在的秒。
  桶值单位是 **tokens / 秒**（桶长 1 秒，所以数值上等于该秒的 token 数），`oldest → newest`。
- `OutputSpeed = (measured + estimated) tokens / 3s`；`EstimatedShare` ∈ [0,1]；无速度时为 0。
- `IsGenerating` = `GeneratingAgents > 0`。`ToolAgents` 是有活动工具调用的会话；两者都受 300 秒 stale 规则约束。
- `AverageToday = Σoutput / Σduration(measured, 今天)`，没有实测为 `null`。
- `PeakToday = max(今日逐秒实测桶的 3 秒滑动平均, 运行期观察到的 live 峰值)`；`PeakAtMs` 取窗口末秒的结束时刻或
  观察到 live 峰值的 now。没有实测且没有 live 峰值为 `null`。
- `RequestsToday` 统计 `EndMs >= todayStart` 的去重响应数量（包括无有效区间的）；`OutputTokensToday` / `InputTokensToday`
  同样按 EndMs 归日。Input 已包含缓存（Codex `input_tokens`；DSH `inputTokens + cacheRead + cacheWrite`）。
- `AgentId` 是 Reader 内部会话文件身份（完整路径），只用于关联，不要显示。
- `FirstContentMs` 是首个输出行时间（Codex），DSH 不记录所以为 null。

## 测量规则（Agent Speed METRICS 的 Buoy 子集）

- 有效测速区间：`StartMs != null && EndMs >= StartMs && EndMs - StartMs <= 15min`；
  不足 500ms 时把起点移到 `EndMs - 500ms` 再算。无效区间的响应用量照算，但不参与速度。
- measured：`Final && 有效区间`；`Final == false` 的未收尾 usage 只按参考速度估计并计入估算。
- 单条实测速度 = `OutputTokens / 有效时长秒`，包含首字等待；近期参考速度不取每条速度的平均，而是
  `Σoutput / Σduration`：该 Agent 近 10 分钟最多 3 条实测；没有就同模型近 30 分钟最多 10 条，再同来源近 30 分钟最多 10 条。
- 3 秒窗口 `[now-3000, now]`：实测按区间重叠比例摊入；进行中（`Phase == Generating`，`InFlightStartMs != null`，
  `now - LastLineMs <= 300s`）的 Agent 从 `max(InFlightStartMs, 该 Agent 最新 EndMs)` 起按参考速度估算，避免重复。
- 今日峰值是逐秒实测桶（覆盖整天）的 3 桶滑动平均最大值，再与运行期实测的 live 峰值取大。
- Engine 也会按 `Key` 去重（保留先出现的），即使 Reader 已经全局去重。

## Reader 行为

- 目录：`<codexHome>/sessions`、`<codexHome>/archived_sessions`（`.jsonl`、`.jsonl.zst`）；
  `<dshHome>/sessions`（递归，`session.v4.jsonl.zstd` 和兼容 `.jsonl`）。
- 只发现最近 2 天修改过且匹配文件名的文件；每轮 stat 已发现文件，内容未变不重读；支持追加。
- DSH `.zstd` 逐帧解码（多帧独立压缩）。不完整尾帧保留字节等下一轮；坏帧/坏行跳过并计入 `MalformedLines`。
- Codex `.jsonl.zst` 是归档，整份解压并在文件变化时重置重读；`.jsonl` 追加读取。
- 跨文件全局 `Key` 先到先得：先读 mtime 更早的文件（同 mtime 按路径 ordinal）。文件被截断/替换重读会释放它先前的 key。
- 返回 `Responses` 为 `EndMs >= min(todayStart, now-30min)`；按 EndMs 升序、Key ordinal。`Agents` 是本轮发现并启用来源的全部会话，
  按 SourceId、Id ordinal。
- 单个文件读失败/目录不可读不抛出，不拖垮其它来源；`Sources[].MalformedLines` 汇总该来源的坏帧与坏行。
- 只读取结构字段（时间、token、模型、来源、项目名、阶段）；不保存或输出对话/提示词/工具内容。

## 全量历史读取：HistoryLogReader

用量历史的回填用 `HistoryLogReader`：它不限制「最近 2 天修改」，会扫描启用来源下的全部
候选会话文件；返回的 `HistoryReadResult.Files` 是本轮成功读取（或命中解析缓存）的会话
文件游标（`Buoy.History.HistoryFileCursor`：`path` / `source` / `length` / `mtime_ticks`）；
读失败的文件不在里面，下次刷新会因游标不一致而重试。

```csharp
public sealed class HistoryLogReader {
    public HistoryLogReader(string? codexHome = null, string? dshHome = null);
    public Task<HistoryReadResult> ReadAsync(long fromMs, long toMs,
        bool codexEnabled = true, bool dshEnabled = true, CancellationToken ct = default);
    public Task<IReadOnlyList<HistoryFileCursor>> ListFilesAsync(
        bool codexEnabled = true, bool dshEnabled = true, CancellationToken ct = default);
    public Task<HistoryReadResult> ReadAllAsync(
        bool codexEnabled = true, bool dshEnabled = true, CancellationToken ct = default);
}

public sealed record HistoryReadResult(
    IReadOnlyList<LiveResponse> Responses,
    IReadOnlyList<LiveQuotaObservation> QuotaObservations,
    int FilesScanned, long MalformedLines,
    IReadOnlyList<HistoryFileCursor> Files);
```

- `ListFilesAsync` 只枚举候选会话文件（不解析内容），返回路径、来源、长度与 mtime；
  `DailyUsageHistory` 用它和上次存下的 `files` 游标比较，完全一致就不必重读日志。
- `ReadAllAsync` 等价于 `ReadAsync(long.MinValue, long.MaxValue, ...)`，用于首次回填。
  `Responses` 仍按 EndMs 升序，并在整个扫描结果上按 `Key` 去重（先读 mtime 更早的文件）；
  按本地日、来源、模型聚合交给 `Buoy.History.DailyUsageAggregator`。
- `HistoryReadResult.Files` 是本次成功读取的会话文件游标（读失败的不写入，下次会重试）；
  `ReadAsync` 的 `Responses` / `QuotaObservations` 仍只含 `[fromMs, toMs)` 内的记录
  （后者按 `ObservedMs`）。
- 和 `LiveSessionReader` 一样，实例内按 (Length, mtime) 缓存每个文件的解析结果，线程安全
  （内部信号量）；同一实例再次读取未变化的文件不会重复解析。

## 测试

```sh
export PATH="$HOME/.dotnet:$PATH"
export NUGET_PACKAGES="$PWD/.nuget/packages"
dotnet test tests/Buoy.Core.Tests/Buoy.Core.Tests.csproj -p:NuGetAudit=false
```
