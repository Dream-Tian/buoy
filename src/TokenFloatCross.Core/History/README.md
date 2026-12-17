# Buoy.History — 每日汇总持久化

`Buoy.History` 把 `Buoy.Live.HistoryLogReader` 读出的 `LiveResponse` 按「本地日 × 来源 × 模型」
聚合成 `DailyUsageRow`，写进本机的 `usage-history.json`；之后历史窗口先读这份日报表，
只在文件游标变化时才回读日志。历史窗口、设置页和后台回填共用 `App.UsageHistory` 这一个
`DailyUsageHistory` 实例。

实现是纯 JSON（schema 1）：没有用 SQLite，也没有新增 NuGet 依赖。只存计数与扫描游标，
不存 prompt、回答或请求 key。

## 模块地图

| 文件 | 入口 | 职责 |
| --- | --- | --- |
| `DailyUsageModels.cs` | `DailyUsageRow`、`HistoryFileCursor`、`DailyUsageSnapshot`、`DailyUsageRefreshResult`、`DailyUsageTime` | 持久化模型与刷新结果；`DailyUsageTime` 是本地日换算的唯一入口（`TryLocalDay` / `FormatDay` / `TryParseDay` / `LocalToday`） |
| `DailyUsageAggregator.cs` | `DailyUsageAggregator.Aggregate(responses, priceTable?)` | `LiveResponse` → 按本地日 × 来源 × 模型的行；逐响应计算用量、测速与费用 |
| `DailyUsageMerger.cs` | `DailyUsageMerger.Merge(stored, fresh)`、`MergeRow` | 已存日报表与新扫描结果按每个 `(day, source, model)` 行取高水位 |
| `DailyUsageRetention.cs` | `Normalize`、`CutoffDay`、`Prune`、`Presets` | 保留期限的归一化、最早保留日与裁剪 |
| `DailyUsageStore.cs` | `Load`、`Save`、`Delete`、`DefaultFileName`、`SchemaVersion` | JSON 读写、读取清洗、同目录临时文件原子替换 |
| `DailyUsageHistory.cs` | `LoadAsync`、`RefreshAsync`、`ClearAsync`、`ClearAndRefreshAsync`、`CurrentSnapshot`、`StorePath` | 唯一协调者：读盘 → 列文件游标 → 按需全量扫描 → 聚合 → 合并 → 裁剪 → 落盘 |
| `DailyUsageReport.cs` | `DailyUsageReports.Build(rows, from, toInclusive, sourceId?)`、`DailyUsageReport`、`DailyUsageTotals` | 把持久化行整理成按日 × 来源的报告；历史窗口与上一段对比共用 |
| `DailyUsageCsv.cs` | `DailyUsageCsv.Build(report)`、`Header` | CSV 导出，表头与旧 `HistoryWindow` 一致 |
| `DailyUsageRanges.cs` | `DailyUsageRanges.Resolve(rangeKey, today)` | 今天 / 昨天 / 7 / 30 / 90 天 / 今年 / 全部 的日期端点与上一段等长区间（纯函数） |

依赖方向：`Buoy.History` → `Buoy.Live`（`HistoryLogReader`、`LiveResponse`、`LiveSpeedEngine`）
与 `Buoy.Pricing`（`PriceTable`）；不依赖 Avalonia。

最小用法：

```csharp
using Buoy.History;
using Buoy.Live;

var reader = new HistoryLogReader();   // 默认 $CODEX_HOME|~/.codex、$DSH_HOME|~/.dsh
var history = new DailyUsageHistory(
    Path.Combine(dataFolder, DailyUsageStore.DefaultFileName), reader);

var snapshot = await history.LoadAsync();      // 只读已落盘历史
var result = await history.RefreshAsync(
    codexEnabled: true, dshEnabled: true, retentionDays: 0);
// result.ScannedLogs == false：文件游标没变，只列举了文件；true 才重读了日志
```

`LoadAsync` / `RefreshAsync` 都可在后台线程调用，实例内部用 `SemaphoreSlim` 串行化；
`CurrentSnapshot` 在第一次 `Load` / `Refresh` 前为 `null`。

## 文件路径

- `DailyUsageStore.DefaultFileName` = `usage-history.json`，放在设置的数据目录
  `CrossSettingsStore.DataFolder`（`LocalApplicationData/Buoy`）：
  - macOS：`~/Library/Application Support/Buoy/usage-history.json`
  - Windows：`%LOCALAPPDATA%\Buoy\usage-history.json`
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
| `files` | `HistoryFileCursor[]` | 上次扫描**成功读取**的会话文件游标；只用于比较是否要重扫，不参与求和 |

`rows` 的每一行（14 个字段，全部是整数或字符串）：

| 字段 | 含义 |
| --- | --- |
| `day` | 本地日 `yyyy-MM-dd`，按响应 `EndMs` 归属 |
| `source` | `codex` / `dsh`（`LiveSources`） |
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
| `source` | `codex` / `dsh` |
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

## 刷新流程

`DailyUsageHistory.RefreshAsync(codexEnabled, dshEnabled, retentionDays, force = false)` 每次都走：

1. 先 `EnsureLoadedAsync`：内存里没有快照就从 `usage-history.json` 读（之后不再反复读盘）。
2. `HistoryLogReader.ListFilesAsync(enabled...)` 只做目录枚举：拿当前候选会话文件的
   `path / source / length / mtime_ticks`，不解析内容。
3. 和快照里的 `files` 比较（路径、长度、mtime、来源都一致，且数量相同），同时比较
   `retention_days`；两者都没变且没有 `force` 时：
   - `ScannedLogs = false`、`FilesScanned = 0`、`MalformedLines = 0`；
   - 不读日志，只按保留期限裁剪（有变化才写盘并刷新 `updated_at_ms`）。
4. 否则（首次、文件新增 / 删除 / 被 touch、开关来源、改保留期限、`force: true`）：
   - `HistoryLogReader.ReadAllAsync` = `ReadAsync(long.MinValue, long.MaxValue)` 全量扫描
     （保留按 `(Length, mtime)` 的每文件缓存和跨文件 `Key` 去重：先读 mtime 更早的文件）；
   - `DailyUsageAggregator.Aggregate` → `DailyUsageMerger.Merge(snapshot.Rows, fresh)` →
     `DailyUsageRetention.Prune`；
   - `DailyUsageStore.Save` 原子落盘（同目录 `usage-history.json.tmp-<guid>` →
     `File.Move(overwrite: true)`，写完 `Flush(flushToDisk: true)`），然后替换内存快照；
   - 返回 `ScannedLogs = true`、`FilesScanned = read.FilesScanned`、
     `MalformedLines = read.MalformedLines`、`Files = read.Files`。`read.Files` 只含成功
     读取（或命中解析缓存）的文件：单个文件读失败（权限 / IO）时它仍计入 `FilesScanned`，
     但不进 `files` 游标，下次 `ListFilesAsync` 看到的列表会和游标不一致，于是重试它。

其他要点：

- 每次 `RefreshAsync` 都先 `ListFilesAsync` 拿游标；文件游标一致时历史窗口的刷新只做
  目录列举。代价是每个文件一次 stat，换来不重读整份日志。
- 文件游标比较是「严格相等」：只改 mtime（哪怕长度不变）也会触发全量重扫。
- 改保留期限也会强制重扫（`snapshot.RetentionDays != normalizedRetention`），所以放宽期限
  且日志还在时，能把已裁掉的旧日子重新回填回来。
- `LoadAsync` 只读磁盘（首次读进内存，之后返回内存快照），不扫日志；文件缺失、损坏或
  版本不认识时返回空快照。
- 全部方法经同一把 `SemaphoreSlim` 串行化；`ClearAsync` 也在同一把锁里。

## 合并规则与取舍

`DailyUsageMerger.Merge(stored, fresh)` 是逐行（每个 `(day, source, model)`）比较，不是
按天或按「天 × 来源」整体替换：

- 同一行 `fresh.Requests >= stored.Requests` → 用 fresh 整行；否则保留 stored 整行。
- 相等时也用 fresh（价格表、模型解析或数字修正可以刷新旧行）。
- fresh 里没有的旧行原样保留；fresh 出现的新行直接加入。
- 不同 model 行互相独立：某一行的请求数变少，不影响同一天其它行的取舍。
- 合并结果再按 `day`、`source`、`model` 序数升序排列。

于是：

- 日志只追加时，fresh 的请求数只会变大（或不变），用 fresh 不会重复计数；反复刷新幂等。
- 源日志被删时，fresh 要么少一档、要么这一档请求数变小，stored 被保留；已删除日志的日子
  不会从历史里消失。
- 代价是**没有逐响应 key、也没有按文件贡献记录**：`files` 只是「上次看到哪些文件」的
  游标，不参与求和。同一天同一行如果一部分日志被删、另一部分又新增，只能按这一行的总
  请求数决定整行取新还是取旧，无法精确拆开两部分：
  - 已存 A(2 条) + B(2 条) = 4，A 的日志被删、B 追加到 3 条：`3 < 4`，保留 stored，
    B 新增的 1 条不会记上；
  - 同样已存 4，A 被删、B 涨到 5 条：`5 >= 4`，整行换成 fresh，A 的 2 条贡献就丢了。

参考实现按文件贡献入账，在「A 删、B 增」时能分别保留旧文件贡献并重算 B；Buoy 的 JSON
只有行级汇总，这是有意的简化。要精确到「文件贡献 + 响应 key」需要另存每文件的贡献账
（参考用 SQLite 做这件事），当前版本没有做。

## 保留期限与清空

### 保留期限

- 设置在 `CrossAppSettings.HistoryRetentionDays`，默认 `0` = 永久；
  `NormalizedHistoryRetentionDays` 读写时都调用 `DailyUsageRetention.Normalize`：
  `<= 0` → 0，最大 `36500` 天。
- 设置页档位：永久 / 30 / 90 / 180 / 365 / 730 天（`DailyUsageRetention.Presets` 是
  `{0, 30, 90, 180, 365, 730}`）。
- `N` = 保留最近 N 个本地日（含今天）：`cutoff = LocalToday(nowMs) - (N - 1)`；
  `Prune` 删掉 `day < cutoff` 的行。`RefreshAsync` 无论是否重扫都会走一遍 `Prune`。
- 只动 `usage-history.json` 里的 rows，不动 Codex / DSH 的源日志，也不改 `files`。
- 放宽期限会强制重扫（见上）；如果那些日子的日志已被删除，就回填不回来。

### 清空并回填

- 设置页「清空历史…」先弹确认，确认按钮是「确认清空并回填」而不是「清空」——
  `App.ClearUsageHistoryAsync` 调的是 `UsageHistory.ClearAndRefreshAsync(...)`：它在**同一把
  gate** 里先删汇总、清内存快照，再 `force: true` 全量重建。这样两步之间不会插进定时器
  或历史窗口的刷新，也不会出现「其实已经重建了却被当成没变化」的误报。
  - `ClearLockedAsync` 删除 `usage-history.json`（没有文件时是 no-op），把内存快照换成空
    快照（保留原来的 `retention_days`，`updated_at_ms` 记为当前时间）；
  - 紧接着的 `RefreshLockedAsync(force: true)` 按现有日志全量重建。
  - 单独的 `ClearAsync` 只做第一步（删汇总并清内存，不自动回填），供测试和显式两步调用。
- 所以如果源日志还在，历史会被重建回来，并不是「清屏」；源日志已经被删的日子则无法恢复。
- 源日志完全不受影响。历史窗口在设置页操作后通过 `MainWindow.ReloadHistoryWindow()` 重画。

## UI 接线

- `App.axaml.cs`：
  - `App.UsageHistory`：唯一 `DailyUsageHistory` 实例，路径
    `SettingsStore.DataFolder/usage-history.json`，和历史窗口、设置页共用
    `App.HistoryReader`（带每文件解析缓存）。
  - `App.RefreshUsageHistoryAsync(force)`：带 `Settings.CodexLiveEnabled`、`DshLiveEnabled`、
    `NormalizedHistoryRetentionDays` 调 `UsageHistory.RefreshAsync`。
  - `App.StartUsageHistoryBackfill()`：主窗口首次 `Opened` 且首轮 `RefreshAsync` 之后调用；
    `Interlocked` 保证只启动一次；立刻后台刷新一次，然后 `DispatcherTimer` 每 10 分钟一次。
    回调走 `RefreshUsageHistoryQuietlyAsync`，失败只 `Trace.WriteLine`，不崩、不弹窗。
    窗口隐藏 / 只驻留菜单栏时定时器也继续跑。
  - `App.ClearUsageHistoryAsync()`：`UsageHistory.ClearAndRefreshAsync`，对应「清空并回填」。
- `HistoryWindow.axaml.cs`：
  - `Opened` 和每次切范围 / 来源都调 `LoadAsync`：先 `App.UsageHistory.LoadAsync()` 读盘，
    再 `App.UsageHistory.RefreshAsync(...)`；刷新抛异常（不是取消）时回退到已落盘快照，
    并在页脚显示「日志更新失败：…」。
  - 摘要卡、上一段对比、堆叠图、平均速度线与 CSV 都由
    `DailyUsageReports.Build(rows, from, to, source)` 的同一个 `DailyUsageReport` 构建；
    范围恒为本地日含端点，`all` 的最早一天取 `rows` 里最早的 `day`，无数据时用今天。
  - 导出用 `DailyUsageCsv.Build(report)`：表头仍是
    `date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests`，
    按日期 × 来源、仅 `Requests > 0` 的行；与界面共用同一份报告。
  - 窗口仍没有单日按来源 / 模型下钻；模型维度已按行落盘，但窗口把同来源的各模型行直接相加。
- `SettingsWindow.axaml`「关于」页新增「用量历史与每日汇总」分组：
  - 「已保存的每日汇总」：`CurrentSnapshot.Rows.Count`、文件大小与 `updated_at_ms` 的本地时间；
  - 「立即更新」：`RefreshUsageHistoryAsync`，结果显示已扫文件数或「日志没有变化，沿用 N 条」；
  - 「保留期限」ComboBox：永久 / 30 / 90 / 180 / 365 / 730 天；改动先存设置，再刷新，
    并让已打开的历史窗口重载；
  - 「清空历史…」→ 确认区（取消 / 确认清空并回填）。

## 兼容与容错

- **读取**：`DailyUsageStore.Load` 遇到文件不存在、空文件、坏 JSON、`schema_version != 1`
  都返回空快照（`Trace.WriteLine` 记录），不抛异常；下次 `RefreshAsync` 按现有日志重建。
- **读取清洗**：坏 `day` 行直接忽略；数值为负截 0；`source` trim、`model` 空值补空串；
  `retention_days` 归一化；`files` 里空路径丢弃、数值截 0。
- **写盘**：`DailyUsageStore.Save` 先写同目录临时文件并 `Flush(flushToDisk: true)`，再用
  `File.Move(temp, Path, overwrite: true)` 原子替换；任何一步失败会删临时文件并抛出，
  旧文件保持原样。`Save` 失败时内存快照还没替换，下次刷新仍按旧快照比较。
- **不崩**：后台回填 / 定时刷新 `catch` 后只 Trace；历史窗口刷新失败用已落盘数据并显示
  提示；设置页的立即更新 / 改期限 / 清空把异常写到 `StatusText`。
- **隐私**：`rows` 只有计数，`files` 只有路径 / 来源 / 长度 / mtime；`Persisted_summary_never_contains_conversation_text`
  测试会往日志里塞一段秘密文本并断言它不出现在 `usage-history.json`。

## 测试与命令

- `tests/Buoy.Core.Tests/DailyUsageHistoryTests.cs`（19 个 `[Fact]`）：
  - 聚合：本地日 × 来源 × 模型分组、measured 速度与费用对齐旧窗口口径、免费 vs 未定价、
    超范围时间戳跳过、负数截 0；
  - 合并与保留：`fresh.Requests < stored.Requests` 保留 stored、相等 / 更大用 fresh、新档
    合并；`Normalize` / `CutoffDay` / `Prune` 的边界日；收紧后裁剪、放宽后从仍在的日志回填；
  - 端到端：回填落盘、删源日志后仍保留、追加不重复计数、删掉两个文件之一保留高水位、
    游标一致不重扫（`ScannedLogs=false`）、mtime 改动 / `force` 重扫；`ListFilesAsync` 与
    `ReadAllAsync` 的游标一致；清空只删汇总再回填、禁用来源不扫描但已存行保留、
    坏 JSON / 未知 schema 后重建；读失败的文件不进游标、权限恢复后能补上；`ClearAndRefreshAsync`
    一次操作重建且游标正确；`HistoryRetentionDays` 默认 0 与归一化；
    范围预设的起止日与上一段区间（7d / 30d / 90d 等）与旧窗口一致；
  - 存储：snake_case 字段往返、`AverageSpeed` 不入库、坏日期与负数清洗、不含对话文本。
- `tests/Buoy.Core.Tests/DailyUsageReportTests.cs`（14 个 `[Fact]`）：`Build` 的按日 × 来源
  聚合与空日补零、来源过滤（忽略大小写，null / 空 / `all` 等价）、活跃天与最高日并列取
  最早、覆盖速度重算、未定价计数、来源排序；`Csv.Build` 的表头 / 顺序 / 格式 / 空报告 /
  不修改报告、列合计与报告合计一致、null 参数。
- 当前运行 `dotnet test` 共 **96** 个测试全部通过（原有 63 个，新增 19 + 14 = 33 个）。

```sh
export PATH="$HOME/.dotnet:$PATH"
export NUGET_PACKAGES="$PWD/.nuget/packages"
dotnet test tests/Buoy.Core.Tests/Buoy.Core.Tests.csproj -p:NuGetAudit=false
```
