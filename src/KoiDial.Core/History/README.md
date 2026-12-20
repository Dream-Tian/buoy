# KoiDial.History — 每日汇总持久化

桌面应用的 `App.HistoryReader` 提供一个共享索引。将它传入 `DailyUsageHistory` 构造器后，
读取器会按需打开 `usage-history.sqlite3`。历史窗口、设置页和后台回填共用 `App.UsageHistory`。
`usage-history.json` 继续作为向后兼容的日报表和加载失败时的回退副本。

## 模块地图

| 文件 | 入口 | 职责 |
| --- | --- | --- |
| `DailyUsageModels.cs` | `DailyUsageRow`、`HistoryFileCursor`、`DailyUsageSnapshot`、`DailyUsageRefreshResult`、`DailyUsageTime` | 持久化模型与刷新结果；`DailyUsageTime` 是本地日换算的唯一入口（`TryLocalDay` / `FormatDay` / `TryParseDay` / `LocalToday`） |
| `DailyUsageAggregator.cs` | `DailyUsageAggregator.Aggregate(responses, priceTable?)` | `LiveResponse` → 按本地日 × 来源 × 模型的行；逐响应计算用量、测速与费用 |
| `DailyUsageMerger.cs` | `DailyUsageMerger.Merge(stored, fresh)`、`MergeRow` | 已存日报表与新扫描结果按请求数合并的旧版兼容 API，当前刷新不再调用 |
| `DailyUsageRetention.cs` | `Normalize`、`CutoffDay`、`Prune`、`Presets` | 保留期限的归一化、最早保留日与裁剪 |
| `DailyUsageStore.cs` | `Load`、`Save`、`Delete`、`DefaultFileName`、`SchemaVersion` | JSON 读写、读取清洗、同目录临时文件原子替换 |
| `DailyUsageHistory.cs` | `LoadAsync`、`RefreshAsync`、`ClearAsync`、`ClearAndRefreshAsync`、`CurrentSnapshot`、`StorePath` | 协调数据库刷新、保留期限、清空和 JSON 导出 |
| `DailyUsageReport.cs` | `DailyUsageReports.Build(rows, from, toInclusive, sourceId?)`、`DailyUsageReport`、`DailyUsageTotals` | 把持久化行整理成按日 × 来源的报告；历史窗口与上一段对比共用 |
| `DailyUsageCsv.cs` | `DailyUsageCsv.Build(report)`、`Header` | CSV 导出，表头与旧 `HistoryWindow` 一致 |
| `DailyUsageRanges.cs` | `DailyUsageRanges.Resolve(rangeKey, today)` | 今天 / 昨天 / 7 / 30 / 90 天 / 今年 / 全部 的日期端点与上一段等长区间（纯函数） |

依赖方向：`KoiDial.History` → `KoiDial.Live`（`HistoryLogReader`、`LiveResponse`、`LiveSpeedEngine`）
与 `KoiDial.Pricing`（`PriceTable`）；不依赖 Avalonia。

最小用法：

```csharp
using KoiDial.History;
using KoiDial.Live;

using var reader = new HistoryLogReader(watch: true);   // 默认读取各 agent 的本地会话目录（见 Live README）
var history = new DailyUsageHistory(
    Path.Combine(dataFolder, DailyUsageStore.DefaultFileName), reader);

var snapshot = await history.LoadAsync();      // 只读已落盘历史
var result = await history.RefreshAsync(
    new[] { "codex", "claude", "dsh", "gemini", "opencode" }, retentionDays: 0);
// 旧签名 RefreshAsync(codexEnabled: true, dshEnabled: true, retentionDays: 0) 仍可用，只启用 Codex / DSH。
// result.ScannedLogs == false：文件游标没变，只列举了文件；true 表示执行了更新，实际读取字节可查 reader.LastRead
```

`LoadAsync` / `RefreshAsync` 都可在后台线程调用，实例内部用 `SemaphoreSlim` 串行化；
`CurrentSnapshot` 在第一次 `Load` / `Refresh` 前为 `null`。

## 文件路径

- `DailyUsageStore.DefaultFileName` = `usage-history.json`，放在设置的数据目录
  `CrossSettingsStore.DataFolder`。升级用户沿用现有的 `LocalApplicationData/Buoy` 目录。新安装的默认路径如下。
  - macOS：`~/Library/Application Support/KoiDial/usage-history.json`
  - Windows：`%LOCALAPPDATA%\KoiDial\usage-history.json`
- `App.UsageHistory` 在 `App.axaml.cs` 里用 `Path.Combine(SettingsStore.DataFolder, ...)`
  构造，和 `app-settings.json` 同目录；历史数据不写进设置文件。
- 文件由第一次 `RefreshAsync` 创建（主窗口首次 `Opened` 之后的后台回填）；没有文件时
  `LoadAsync` 返回空快照，不会报错。

## 数据形状（schema 1）

顶层对象是 snake_case（`DailyUsageModels.cs` 的 `[JsonPropertyName]`）：

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `schema_version` | int | 当前 `1`（`DailyUsageStore.SchemaVersion`）；不是 1 的文件当空快照 |
| `updated_at_ms` | long | 上次成功落盘的 Unix 毫秒 |
| `retention_days` | int | 落盘时的保留期限；`0` = 永久 |
| `rows` | `DailyUsageRow[]` | 唯一的日报表；按 `day` → `source` → `model` 序数升序 |
| `files` | `HistoryFileCursor[]` | 上次扫描**成功读取**的会话文件游标；用于旧数据迁移与核对文件变化 |

`rows` 的每一行（14 个字段，全部是整数或字符串）：

| 字段 | 含义 |
| --- | --- |
| `day` | 本地日 `yyyy-MM-dd`，按响应 `EndMs` 归属 |
| `source` | `LiveSources` 的 16 个来源 id：`codex` / `dsh` / `claude` / `gemini` / `opencode` / `kimi` / `grok` / `pi` / `omp` / `codebuddy` / `qoder` / `commandcode` / `workbuddy` / `workbuddy-ai` / `antigravity` / `zcode` |
| `model` | 日志给出的模型名；空串表示日志没给（`DailyUsageAggregator.UnknownModel`） |
| `requests` | 响应条数 |
| `input_tokens` | 输入 token 合计，含缓存读取与写入 |
| `cached_input_tokens` | 缓存读取 |
| `cache_write_input_tokens` | 缓存写入 |
| `output_tokens` | 输出 token（reasoning 已含在 output 内，不重复加） |
| `reasoning_tokens` | reasoning token |
| `measured_output_tokens` | 只算 `Final` 且通过 `LiveSpeedEngine.TryGetSpeedInterval` 的响应输出之和 |
| `measured_ms` | 同上响应的测速时长之和 |
| `cost_micro_usd` | 扫描时用内置价目表逐响应算出的 micro-USD 合计（$1 = 1,000,000） |
| `unpriced_requests` | 未知价格的请求数；这些请求的 `cost_micro_usd` 按 0 计，但不是「免费」 |

`DailyUsageRow.AverageSpeed` 是 `measured_*` 的派生属性（带 `[JsonIgnore]`），不写入文件；
读回后按 `AverageSpeed => MeasuredMs > 0 ? MeasuredOutputTokens * 1000d / MeasuredMs : null`
重新计算。

`files` 的每一项（`HistoryFileCursor`）：

| 字段 | 含义 |
| --- | --- |
| `path` | 候选会话文件完整路径 |
| `source` | `LiveSources` 的来源 id |
| `length` | 读取时的文件长度（字节） |
| `mtime_ticks` | 读取时的 `LastWriteTimeUtc.Ticks` |

例如（实际写出是紧凑单行 JSON，这里为了阅读展开）：

```json
{
  "schema_version": 1,
  "updated_at_ms": 1765972800000,
  "retention_days": 0,
  "rows": [
    {
      "day": "2026-12-17",
      "source": "codex",
      "model": "gpt-6.1-sol",
      "requests": 12,
      "input_tokens": 123456,
      "cached_input_tokens": 50000,
      "cache_write_input_tokens": 0,
      "output_tokens": 7890,
      "reasoning_tokens": 1200,
      "measured_output_tokens": 7000,
      "measured_ms": 95000,
      "cost_micro_usd": 123456,
      "unpriced_requests": 0
    }
  ],
  "files": [
    {
      "path": "/Users/me/.codex/sessions/2026/12/17/rollout-xxx.jsonl",
      "source": "codex",
      "length": 12345,
      "mtime_ticks": 638000000000000000
    }
  ]
}
```

## 聚合口径

`DailyUsageAggregator.Aggregate` 与原来 `HistoryWindow` 直接从响应现算完全同口径：

- **分日**：按响应的 `EndMs` 换算本地日（`DailyUsageTime.TryLocalDay`）；时间戳超出
  `DateTimeOffset` 可表示范围（留两天余量）时跳过，不进入日报表，也不参与计价。
- **分档**：`(day, source.Trim(), model.Trim())`，没有模型归到空串 `""`；
  输出按 `day`、`source`、`model` 序数升序。
- **请求数**：响应条数。**输入**：`InputTokens` 之和（日志口径已含缓存）；缓存读写、
  输出、reasoning 分别求和；所有计数先截到 0 再累加。
- **测速**：只算 `Final == true` 且 `LiveSpeedEngine.TryGetSpeedInterval` 成功的响应，
  `measured_output_tokens` / `measured_ms` 直接求和，平均速度是 `Σoutput / Σms`（不是
  每日均值再平均）；不合法或未收尾的响应仍计入用量，不参与测速。
- **费用**：默认 `PriceTable.Bundled`，逐条 `PriceTable.CostMicroUsd(response)` 求和；
  返回 `null` 的未知价请求计入 `unpriced_requests`，费用按 0 计——不是「免费」；
  免费模型返回 0 价，`unpriced_requests` 仍为 0。费用是扫描当时的价目表结果，写入
  `cost_micro_usd` 后不再随价目表变化回算（除非再次重扫并整档替换）。

## 增量索引和升级

- `Live/HistoryLogReader.cs` 在后台串行处理所有本地读取。`LogDirectory` 监听目录，
  `LogFileReader` 负责文件校验、分块读取、解析和断点。`SessionIndex` 使用 Microsoft.Data.Sqlite。
- SQLite 的 `files` 保存路径、文件大小、修改时间、创建时间、首尾校验摘要及解析器状态。
  `events` 保存结构化用量、额度观测及 WorkBuddy 事件。请求键在落盘前转为 SHA-256 摘要。
  `dirty` 记录需要重新聚合的本地日期。`daily` 和 `metadata` 保存日报与最后生成的快照。
  同一文件的事件与进度一起提交，文件读取异常回滚到该文件的保存点。取消或数据库写入失败回滚整个事务。
- 初次打开先把原 JSON 复制到 `usage-history.json.pre-sqlite.bak`，已有备份不会被覆盖。
  旧日报作为 `legacy` 导入。首次解析各文件时，旧游标之前的响应记入 `matched`，
  没有对应游标时按旧汇总时间估计覆盖范围。按日、来源、模型从旧计数中扣除已匹配的部分，
  余量与去重后的索引相加。完全匹配的日期清理迁移对照数据。首次迁移前已被改写、移动
  或删除的日志缺乏逐请求身份，无法确定全部重叠关系，因此保留原始备份。
- 多个文件中相同请求由首个已入库记录贡献一次。日志被删除后贡献仍在，文件改写会在事务
  内替换该路径的记录。刷新只重新聚合受影响的日期。实时页、额度估算和 WorkBuddy 查询
  只展示启用且当前存在的来源文件。两个 WorkBuddy 版本分别计入日报，兼容接口的事件不重复汇总。
- Antigravity 的每个会话库各有一个断点。主文件或 WAL 变化时，只替换这个会话的贡献。
  数据库繁忙时保留旧的汇总，下一轮再尝试读取。
- OpenCode 的 `opencode.db` / `-wal` 签名变化时，`HistoryLogReader.SyncOpenCode` 在同一读事务中
  检查表结构并重放会话与消息。成功后通过 `SessionIndex.ReplaceSourceEvents` 整体替换旧事件，
  包括有效空库。文件缺失、结构不兼容或读取失败时保留已索引的历史，返回 `SourceWarning` 并在下次刷新重试。
- ZCode 同样不是逐行追加：`HistoryLogReader.SyncZCode` 在数据库与 `-wal` 签名变化时读取一份完整 SQLite
  快照，按路径替换事件并保存一个游标。数据库消失时保留已落盘的日报，重新出现后再次按当前快照替换。
- SQLite 成功提交后再原子替换兼容 JSON。两步之间退出或写 JSON 失败时，
  下次刷新可从数据库恢复。不要在应用运行时单独替换 JSON 来恢复数据库。
- 保留期限按本地日裁剪本机会话事件、观测和日报。放宽期限时，仍在磁盘上的会话
  从头索引。清空并回填在同一事务中完成。两者均不修改原始日志和迁移备份。

## 重复刷新与区间查询

- `SessionIndex` 复用同一连接的日报快照。回滚、清空和 SQLite 的 `data_version` 变化会清空缓存，下一次查询从数据库恢复。
- `DailyUsageIndex` 在选定设备后按本地日排序，二分定位日期边界。切换日期和来源只重算当前区间及对应的上一段。悬停查询只统计选中日期的行。
- `HistoryLogReader.ReadCodexQuotaHistoryAsync` 让同步和估算共用同一份本机记录，不缓存官方配额查询的结果。断点变化、保留期限变化、时间回拨、未来记录进入窗口、最早的记录移出窗口时重新查询。响应和观测合计超过 12 万条时不保留该缓存。
- 文件夹缓存仅在当前目录实例内有效，不增加共享字段。容量、完整重读与基准测试见[同步说明](../../../docs/usage-sync.md#性能验证)。

## 测试

`IncrementalIndexTests` 覆盖跨进程重开、追加字节数、跨帧断点、目录监听、并发读、
历史迁移、删除与改写、额度观测及 SQLite 写失败回滚。原有历史、日报、定价和测速测试继续运行。

```sh
dotnet test tests/KoiDial.Core.Tests/KoiDial.Core.Tests.csproj -c Release
```
