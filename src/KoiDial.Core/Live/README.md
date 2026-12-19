# KoiDial.Live — 实时速度 Core API

`KoiDial.Live` 从本机常用 coding agent 的本地会话计算 3 秒实时速度、今日汇总与 300 秒曲线。
桌面应用调用 `App.HistoryReader.ReadLiveAsync`，与额度估算、历史、WorkBuddy 共享
[本地 SQLite 索引](../History/README.md)。独立使用 `LiveSessionReader` 时采用内存索引。
源日志始终只读。

## 最小用法

```csharp
using KoiDial.Live;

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
- `Compute` 同步计算，不读文件。同一实例按顺序调用。响应快照未变化时复用今日统计，仍按当前时钟更新曲线、输入 TPM 和进行中的估算。跨日、响应修正、时钟回拨或未来记录到达时会重新计算。调用 `Reset()` 可清除缓存。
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
    public string? SessionTitle { get; init; } // 仅用于本机实时显示，不序列化
    public string? ParentSessionId { get; init; } // 日志或数据库明确提供的父会话 ID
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

```

以下三层均继承 `LiveMeterFrame`，共用同一组速度、用量与曲线字段。

| 层级 | 类型 | 附加字段 |
| --- | --- | --- |
| 总览 | `LiveSpeedFrame` | `NowMs`、`TodayStartMs`、`Sources` |
| 来源 | `LiveSourceFrame` | `SourceId`、`Sessions`（逐智能体）、`Conversations`（主会话合计） |
| 会话 | `LiveSessionFrame` | `Agent`、`Key`（来源、文件身份、会话 ID）、`Members`（聚合行明细） |

- `LiveSources.All` 是固定来源顺序：`codex`, `dsh`, `claude`, `gemini`, `opencode`, `kimi`, `grok`, `pi`, `omp`, `codebuddy`, `qoder`, `commandcode`, `workbuddy`, `workbuddy-ai`, `antigravity`, `zcode`。
  `LiveSourceInfo`（`LiveSources.Catalog`）带显示名、固定画刷键和设置页的目录提示。没有数据的来源也要给零值，
  `AverageToday` / `PeakToday` / `PeakAtMs` 为 `null`。
- `LiveSourceDetector` 通过 `LiveSourceLocations` 的数据路径、PATH / 常见 CLI 安装目录和 macOS 应用目录，
  返回每个来源的 `Installed`、`Used`、安装路径与数据路径。`CrossAppSettings` 只把检测到的来源作为自动默认；
  用户手动开启的来源记在 `ExplicitlyEnabledLiveSources`，关闭的来源记在 `DisabledLiveSources`（Codex / DSH 沿用两个 Bool 字段），
  二者优先于之后的自动检测结果。`DetectedLiveSources` 是每次 `CrossSettingsStore.Load` / 设置页重新检测时的运行时结果，不写入配置。
- `BucketStartMs` 是 300 个 1 秒桶中最老一桶的起点（整秒 Unix ms），最后一个是 `nowMs / 1000` 所在的秒。
  桶值单位是 **tokens / 秒**（桶长 1 秒，所以数值上等于该秒的 token 数），`oldest → newest`。
- `OutputSpeed = (measured + estimated) tokens / 3s`；`EstimatedShare` ∈ [0,1]；无速度时为 0。
- `InputTokensLastMinute` 为 `(nowMs - 60000, nowMs]` 内按 `EndMs` 记录的输入量（含缓存）。按分钟滚动，可跨午夜。日志可能到请求结束才给出用量，因此不能推断输入处理耗时。
- `IsGenerating` 由 `GeneratingAgents > 0` 判定，静默满 30 秒的生成会话转入 `WaitingAgents`。工具调用单独计入 `ToolAgents`。最后一行超过 300 秒后视为空闲。
- `AverageToday` 是今日有效实测总输出除以请求总耗时，含首字等待。并行时请求时长逐条累加，表盘则按同一时间窗累加各会话的输出。
- `GenerationAverageToday` 只统计首段时间位于请求内且距结束至少 500 ms 的实测响应，用这些响应的总输出除以首段至完成的总时长。`GenerationSamplesToday` 为有效样本数。缺少样本时均速为 `null`。
- `PeakToday` 只用今日完成的实测响应，按毫秒时间戳求日内任意 3 秒窗口的最大平均输出。跨日请求只计午夜后的重叠部分。`PeakAtMs` 是最佳窗口结束时刻。估算不会抬高峰值。
- `RequestsToday` 统计 `EndMs >= todayStart` 的去重响应数量（包括无有效区间的）；`OutputTokensToday` / `InputTokensToday`
  同样按 EndMs 归日。Input 已包含缓存（Codex `input_tokens`；DSH `inputTokens + cacheRead + cacheWrite`；
  Claude `input + cacheCreation + cacheRead`；Gemini `input + tool`；OpenCode `input + cache.read + cache.write` 等，
  每家的归一化口径在对应解析器顶部注明）。
- `CachedInputTokensToday` 是 `InputTokensToday` 中命中缓存读取的部分，聚合时不超过同范围的输入总量；
  `CacheHitRateToday = CachedInputTokensToday / InputTokensToday`，今日尚无输入时为 `null`。
- `AgentId` 是 Reader 内部会话文件身份（完整路径），只用于关联，不要显示。
- `SessionTitle` 按来源和会话 ID 匹配。Codex 使用 `session_index.jsonl` 中最后一条有效的 `thread_name`，DSH 使用 `storages/session_projcache/sessions/<id>.json` 中的 `record.rows.title.val`。ZCode 和 OpenCode 分别使用 `session.title` 和 `session_v2.title`。标题缺失或缓存损坏时，界面退回项目名。标题不会序列化，改名不影响统计或选中状态。
- 父会话 ID 来自 Codex 的 `source.subagent.thread_spawn.parent_thread_id`、DSH 的 `parentSession` 或 ZCode 与 OpenCode 的 `parent_id`。仅在同一来源内沿父 ID 追溯，遇到缺失、歧义或循环时单独显示。主会话合计包含子智能体的用量和实时速度，命中率、均速、峰值根据去重后的请求重算。总览和来源只累加原始智能体。
- `FirstContentMs` 是首个输出行 / 首 token 的时间；Codex、Claude、CodeBuddy 与 WorkBuddy（新版 attempts）等会填，DSH、Gemini 等不记录所以为 `null`。

## 测量规则（Agent Speed METRICS 的 KoiDial 子集）

- 有效测速区间：`StartMs != null && EndMs >= StartMs && EndMs - StartMs <= 15min`；
  不足 500ms 时把起点移到 `EndMs - 500ms` 再算。无效区间的响应用量照算，但不参与速度。
- measured：`Final && 有效区间`；`Final == false` 的未收尾 usage 只按参考速度估计并计入估算。
- 单条实测速度为输出除以有效时长，包含首字等待。参考速度用同来源、同会话、同模型最近 10 分钟最多 3 条实测的总输出除以总时长。模型未知或没有样本时不估算。
- 3 秒窗口按响应区间与窗口重叠的时长计入。进行中会话从 `max(InFlightStartMs, 本会话最新 EndMs)` 起估算，避免重复。无新日志 10 秒后线性衰减，满 30 秒停止估算。完成后由实测值替换。
- 引擎在来源内按 `Key` 去重，保留先出现的记录。不同来源的会话互不借用参考速度。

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
| `codebuddy`、`workbuddy`、`workbuddy-ai` | `WorkBuddySessionParser` | 三个来源独立计数，读取 `providerData.usage` / `rawUsage`；新版 `rawUsage.model_calls` 最后一条给 measured start / first token；同 messageId 的输出项与 `model-usage` 合并。 |
| `antigravity` | `AntigravityReader` | 只读每个会话的 SQLite 元数据，从已结束的 `PLANNER_RESPONSE` 提取用量，按响应 ID 跨库去重。模型名取自 `gen_metadata` 或 `executor_metadata`，跳过对话正文。 |
| `zcode` | `ZCodeReader`（SQLite） | `~/.zcode/cli/db/db.sqlite`（`$ZCODE_DATA_BASE_DIR`）；读取 `session` / `model_usage`，并用最新 `message` 与运行中的 tool `part` 判断阶段。运行中的行不发响应，输入包含缓存，按数据库快照替换索引事件。 |
| `commandcode` | `CommandCodeSessionParser` | format 3 的 session 头 + `message.meta.createdAt` 定区间；无 version 3 头的文件整份忽略。 |

### upsert 与跨文件去重

- `UpsertsResponses == true` 的解析器把同 key 的后续记录当作更新：`SessionIndex.EventWriter.AddResponse(..., upsert: true)`
  用 `ON CONFLICT(path,kind,id) DO UPDATE` 覆盖事件，并把旧日标脏。Codex / DSH 保持“重复 key 跳过”。
- 去重仍在查询层做：`SessionIndex.Read` 只保留该 key 最早一行（`rowid` 最小）的事件；文件按 mtime 升序优先入库，
  所以 fork / 复制出来的历史文件即使 emit 了重复 key 也只算原文件的一份。
- `AgentId` 对文件来源是完整路径。OpenCode 的 `AgentId` 是 `数据库路径#session id`，同时作为它的合成“文件路径”出现在
  `HistoryReadResult.Files` 与 `LiveSourceStatus.FileCount` 里。ZCode 的 `AgentId` 也是 `数据库路径#session id`，
  但它的合成文件游标以数据库路径为单位。

## 读取、断点和缓存

- `HistoryLogReader` 支持 `ReadLiveAsync`、`ReadAsync(fromMs, toMs)`、`ReadAllAsync`、
  `ReadWorkBuddyAsync` 和仅枚举文件的 `ListFilesAsync`。调用方负责 Dispose。
- Codex 日志、`session_index.jsonl` 和 `auth.json` 共用 `LiveSourceLocations.ResolveCodexHome`，
  优先使用 `CODEX_HOME`，默认目录为 `~/.codex`。Codex 发现 `sessions` 与 `archived_sessions`，DSH 发现 `sessions`。其它来源的目录和筛选规则见
  `HistoryLogReader` 构造函数（`IsGeminiTranscript` / `IsKimiTranscript` / `IsGrokTranscript` /
  `IsOmpTranscript` / `IsCommandCodeTranscript` 等）。实时只用最近两天修改的文件，返回今日或最近 30 分钟的响应。
  历史按结束时间、额度观测按观测时间筛选，时间范围左闭右开。
- OpenCode 不在目录监听里：每次 `Sync` 比较 `opencode.db` 与 `-wal` 的长度和 mtime 签名，变了就重读 SQLite、
  `SessionIndex.ReplaceSourceEvents` 替换它上次的全部事件。ZCode 同理比较数据库和 `-wal` 的签名，替换该路径的
  全部事件。签名没变时复用上一次结果。OpenCode 源库缺失、读取失败或表结构不兼容时，清除实时会话，
  保留已索引的用量，恢复后按新快照替换。有效空库仍会清空其历史贡献。`ReadLiveAsync`
  的内存缓存也把这份签名当失效条件，所以数据库（含 `-wal`）变化会立刻重读。
- 启用 `watch: true` 时，桌面端合并一秒内的通知，调用 `ProcessChangesAsync`。
  无变更的实时帧复用快照。读取时每隔 30 秒重新核对目录，监听创建失败时缩短为 3 秒。
  打开历史和后台每 10 分钟的刷新都会主动核对文件清单。
- 文件变化后校验创建时间以及原文件头尾各至多 1 KiB 的摘要。
  对正常追加的 JSONL 只解析新增字节，半行从上个完整行末尾重读。
  DSH zstd 从未完成帧或跨帧行起点继续，Codex 压缩归档发生变化时整份解压。
  截断、同长度但修改时间变化或校验失败只重建相应文件。旧版 Codex 和 DSH 子会话断点首次进入实时范围或继续写入时，补读一次父会话 ID。
- 同批日志复用基础输入缓冲区。解析器同步消费行内存，回调结束后不保留 JSON 文档或字节切片。
- 首次发现按修改时间和路径排序。相同请求只选最早入库的可用副本。
  磁盘索引返回的 `LiveResponse.Key` 是请求键摘要。解析状态不含对话正文和半行文本。
- `LastRead` 区分日志内容字节、验证字节、重建文件数、续读文件数及目录扫描次数。
  `FilesScanned` 包含检查过的候选文件，不等于从头读取的文件数。
- 新增解析器各自的检查点只序列化状态（阶段、起点、最近 64 条 upsert 的合并值等），不保存原文行。

## 测试

```sh
dotnet test tests/KoiDial.Core.Tests/KoiDial.Core.Tests.csproj -c Release
```
