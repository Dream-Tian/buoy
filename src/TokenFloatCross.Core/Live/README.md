# Buoy.Live — 实时速度 Core API

`Buoy.Live` 从本机常用 coding agent 的本地会话计算 3 秒实时速度、今日汇总与 300 秒曲线。
桌面应用调用 `App.HistoryReader.ReadLiveAsync`，与额度估算、历史、WorkBuddy 共享
[本地 SQLite 索引](../History/README.md)。独立使用 `LiveSessionReader` 时采用内存索引。
源日志始终只读。

## 最小用法

```csharp
using Buoy.Live;

using var reader = new LiveSessionReader();   // 默认目录见 LiveSources 与主 README 的来源表
var engine = new LiveSpeedEngine();     // 每个窗口一个实例

var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var result = await reader.RefreshAsync(nowMs, new[] { "codex", "claude", "dsh", "gemini", "opencode" });
var frame = engine.Compute(result.Responses, result.Agents, nowMs, LiveTime.LocalDayStartMs(nowMs));
```

`RefreshAsync(nowMs, bool codexEnabled, bool dshEnabled)` 是 1.x 的旧入口，只启用 Codex / DSH；
新代码和桌面应用使用 `IReadOnlyCollection<string>` 的启用来源集合
（`CrossAppSettings.EnabledLiveSources`）。`HistoryLogReader` 的 `ReadLiveAsync`、`ReadAsync`、
`ReadAllAsync`、`ListFilesAsync`、`ProcessChangesAsync` 以及 `DailyUsageHistory.RefreshAsync` /
`ClearAndRefreshAsync` 都有同样的两个重载。

- `RefreshAsync` 在 thread pool 上做文件 I/O，内部用信号量串行化；同一时刻保留一个未完成的调用即可（UI 0.5 s 定时器）。
- `Compute` 同步、无 I/O；同一个 `LiveSpeedEngine` 不要并发调用。它只保存「今日运行期 live 峰值」，
  切换 `todayStartMs` 自动重置，也可调用 `Reset()`。
- 用 `LiveTime.LocalDayStartMs(nowMs)` 算本地零点；不要用 `DateTimeOffset.Now.Offset` 拼零点（DST 日可能差一小时）。
- 返回的 `IReadOnlyList` 都是一次性快照（数组）。

## 类型与字段

```csharp
public sealed class LiveSessionReader {
    public LiveSessionReader(string? codexHome = null, string? dshHome = null, string? userHome = null);
    public Task<LiveReadResult> RefreshAsync(long nowMs, bool codexEnabled, bool dshEnabled,
                                             CancellationToken cancellationToken = default);
    public Task<LiveReadResult> RefreshAsync(long nowMs, IReadOnlyCollection<string> enabledSources,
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

- `LiveSources.All` 是固定来源顺序：`codex`, `dsh`, `claude`, `gemini`, `opencode`, `kimi`, `grok`, `pi`, `omp`, `codebuddy`, `qoder`, `commandcode`。
  `LiveSourceInfo`（`LiveSources.Catalog`）带显示名、固定画刷键和设置页的目录提示。没有数据的来源也要给零值，
  `AverageToday` / `PeakToday` / `PeakAtMs` 为 `null`。
- `BucketStartMs` 是 300 个 1 秒桶中最老一桶的起点（整秒 Unix ms），最后一个是 `nowMs / 1000` 所在的秒。
  桶值单位是 **tokens / 秒**（桶长 1 秒，所以数值上等于该秒的 token 数），`oldest → newest`。
- `OutputSpeed = (measured + estimated) tokens / 3s`；`EstimatedShare` ∈ [0,1]；无速度时为 0。
- `IsGenerating` = `GeneratingAgents > 0`。`ToolAgents` 是有活动工具调用的会话；两者都受 300 秒 stale 规则约束。
- `AverageToday = Σoutput / Σduration(measured, 今天)`，没有实测为 `null`。
- `PeakToday = max(今日逐秒实测桶的 3 秒滑动平均, 运行期观察到的 live 峰值)`；`PeakAtMs` 取窗口末秒的结束时刻或
  观察到 live 峰值的 now。没有实测且没有 live 峰值为 `null`。
- `RequestsToday` 统计 `EndMs >= todayStart` 的去重响应数量（包括无有效区间的）；`OutputTokensToday` / `InputTokensToday`
  同样按 EndMs 归日。Input 已包含缓存（Codex `input_tokens`；DSH `inputTokens + cacheRead + cacheWrite`；
  Claude `input + cacheCreation + cacheRead`；Gemini `input + tool`；OpenCode `input + cache.read + cache.write` 等，
  每家的归一化口径在对应解析器顶部注明）。
- `AgentId` 是 Reader 内部会话文件身份（完整路径），只用于关联，不要显示。
- `FirstContentMs` 是首个输出行 / 首 token 的时间；Codex、Claude、CodeBuddy（新版 attempts）等会填，DSH、Gemini 等不记录所以为 `null`。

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

## 来源与解析器

`LogFileReader` 按 `LiveSources` 的 id 选解析器。解析器都是 `ILiveSessionParser`：
`ApplyLine` 解析结构字段、`SaveState` / `RestoreState` 把最小状态放进检查点、`Snapshot` 给出当下的阶段。

| 来源 | 文件与解析器 | 要点 |
| --- | --- | --- |
| `codex` | `CodexSessionParser` | rollout 的 modern `token_usage_record` 与旧式 `token_count`。重复 key 跳过。 |
| `dsh` | `DshSessionParser` | zstd 帧里的顶层事件、`event` 包装、`snapshot` 包装。重复 key 跳过。 |
| `claude` | `ClaudeSessionParser` | `api-request` / user 定起点，同一 `message.id` 的多行 assistant 快照按字段取最大合并（首行创建，后续 upsert）。 |
| `qoder` | `ClaudeSessionParser(qoder: true)` | Qoder CLI 的 Claude 格式：`qodercli:` 前缀、`input_tokens` 已含缓存时不重复加、无 usage 的行只占住起点。 |
| `gemini` | `GeminiSessionParser` | `user` → `gemini` 记录，`$set.messages` checkpoint、`$rewindTo`、`$patch.removeIds`；旧 `.json` 快照未读。 |
| `opencode` | `OpenCodeReader`（SQLite） | `session_v2` / `session_message` 重放；`data.time.streamed` 缺失表示进行中；结果按数据库快照替换索引事件。 |
| `kimi` | `KimiSessionParser` | `wire.jsonl` 的 `llm.request` → assistant 消息 / `step.end`；`step.end` 与消息镜像只算一条。 |
| `grok` | `GrokSessionParser` | `updates.jsonl` 的 `turn_completed.usage.modelUsage` 每个模型桶一条回应；`apiDurationMs` 反推起点；子 agent 不重复计。 |
| `pi` | `PiFamilySessionParser(omp: false)` | session JSONL：`message.timestamp` + `durationMs`；`usage` 条目、compaction / branch summary、toolResult usage 是旁路用量。 |
| `omp` | `PiFamilySessionParser(omp: true)` | 同 Pi，`duration` / `completedAt`，`model_usage` 旁路调用；`sessions` 根下三层及以上视为子 agent。 |
| `codebuddy` | `WorkBuddySessionParser` | WorkBuddy 格式的 `providerData.usage` / `rawUsage`；新版 `rawUsage.model_calls` 最后一条给 measured start / first token；同 messageId 的输出项与 `model-usage` 合并。 |
| `commandcode` | `CommandCodeSessionParser` | format 3 的 session 头 + `message.meta.createdAt` 定区间；无 version 3 头的文件整份忽略。 |

### upsert 与跨文件去重

- `UpsertsResponses == true` 的解析器把同 key 的后续记录当作更新：`SessionIndex.EventWriter.AddResponse(..., upsert: true)`
  用 `ON CONFLICT(path,kind,id) DO UPDATE` 覆盖事件，并把旧日标脏。Codex / DSH 保持“重复 key 跳过”。
- 去重仍在查询层做：`SessionIndex.Read` 只保留该 key 最早一行（`rowid` 最小）的事件；文件按 mtime 升序优先入库，
  所以 fork / 复制出来的历史文件即使 emit 了重复 key 也只算原文件的一份。
- `AgentId` 对文件来源是完整路径。OpenCode 的 `AgentId` 是 `数据库路径#session id`，同时作为它的合成“文件路径”出现在
  `HistoryReadResult.Files` 与 `LiveSourceStatus.FileCount` 里。

## 读取、断点和缓存

- `HistoryLogReader` 支持 `ReadLiveAsync`、`ReadAsync(fromMs, toMs)`、`ReadAllAsync`、
  `ReadWorkBuddyAsync` 和仅枚举文件的 `ListFilesAsync`。调用方负责 Dispose。
- Codex 发现 `sessions` 与 `archived_sessions`，DSH 发现 `sessions`；其它来源的目录和筛选规则见
  `HistoryLogReader` 构造函数（`IsGeminiTranscript` / `IsKimiTranscript` / `IsGrokTranscript` /
  `IsOmpTranscript` / `IsCommandCodeTranscript` 等）。实时只用最近两天修改的文件，返回今日或最近 30 分钟的响应。
  历史按结束时间、额度观测按观测时间筛选，时间范围左闭右开。
- OpenCode 不在目录监听里：每次 `Sync` 比较 `opencode.db` 与 `-wal` 的长度和 mtime 签名，变了就重读 SQLite、
  `SessionIndex.ReplaceSourceEvents` 替换它上次的全部事件。签名没变复用上一次结果；`ReadLiveAsync` 的内存缓存
  也把这份签名当失效条件，所以数据库（含 `-wal`）变化会立刻重读。
- 启用 `watch: true` 时，桌面端合并一秒内的通知，调用 `ProcessChangesAsync`。
  无变更的实时帧复用快照。读取时每隔 30 秒重新核对目录，监听创建失败时缩短为 3 秒。
  打开历史和后台每 10 分钟的刷新都会主动核对文件清单。
- 文件变化后校验创建时间以及原文件头尾各至多 1 KiB 的摘要。
  对正常追加的 JSONL 只解析新增字节，半行从上个完整行末尾重读。
  DSH zstd 从未完成帧或跨帧行起点继续，Codex 压缩归档发生变化时整份解压。
  截断、同长度但修改时间变化或校验失败只重建相应文件。
- 首次发现按修改时间和路径排序。相同请求只选最早入库的可用副本。
  磁盘索引返回的 `LiveResponse.Key` 是请求键摘要。解析状态不含对话正文和半行文本。
- `LastRead` 区分日志内容字节、验证字节、重建文件数、续读文件数及目录扫描次数。
  `FilesScanned` 包含检查过的候选文件，不等于从头读取的文件数。
- 新增解析器各自的检查点只序列化状态（阶段、起点、最近 64 条 upsert 的合并值等），不保存原文行。

## 测试

```sh
dotnet test tests/Buoy.Core.Tests/Buoy.Core.Tests.csproj -c Release
```
