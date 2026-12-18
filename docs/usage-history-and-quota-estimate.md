# 用量历史与 5h / 7d 配额上限估算

> 2026-12-17 · Buoy 1.3.1 · 参考 Agent Speed 1.11.0 · 同日后续更新：每日汇总持久化

这篇记录两部分实现：独立的「用量历史」窗口，以及 ChatGPT 5h / 7d 额度行里的
API 等价金额和上限估算。参考仓库的完整算法在
`references/agent-speed/spec/QUOTAS.md` 第 10 节与 `spec/METRICS.md` 第 9 节，
本文件只记 Buoy 实际采用的部分和差异。

## 1. 用量历史

### 1.1 数据从哪来

- 只统计**本机会话**：Codex 与 DSH。它们的会话记录带每次请求的开始 / 结束时间、
  模型和 token 数，所以能算「平均速度」与逐条 API 等价费用。
- 窗口先读 `usage-history.json` 里已经落盘的日报表（按「本地日 × 来源 × 模型」）；只有
  首次没有这个文件，或会话文件的游标 / 保留期限变了，才用 `Core/Live/HistoryLogReader`
  按需回填：重读全部会话文件，而不是实时页的「今日 ∪ 最近 30 分钟」窗口。
- 回填支持 `sessions` 与 `archived_sessions`、`.jsonl` / `.jsonl.zst`；按文件
  (Length, mtime) 缓存，同一实例第二次查询只做过滤（真实日志首扫约 4.4 s，缓存后约
  0.1–0.2 s）。文件游标一致时不再读日志，只列举文件（见 1.5.2）。
- 时间范围按本地日界线分日；响应按 `EndMs` 归属到结束那一天。历史窗口的日期与来源
  过滤、上一段对比都在持久化行上做；源日志被清理后已落盘的历史仍在。
- 仍然复用实时页的去重与 fork / 子 agent 复制历史规则，避免同一条响应算两次。
- 不并入 NewAPI（小时汇总、只有总量）和 WorkBuddy（没有请求级时间）——它们仍在
  「用量」页，不混进这个有自己口径的历史窗口。

### 1.2 指标口径

| 卡片 | 口径 |
| --- | --- |
| 输出 token | 所选范围内 `LiveResponse.OutputTokens` 之和（代码输出的 reasoning 已在 output 内，不重复加） |
| 输入 token（含缓存） | `InputTokens` 之和，包含缓存读取与缓存写入 |
| 请求 | 响应条数 |
| 平均速度 | 仅用有效测速区间的响应：Σ measured output ÷ Σ measured duration，**不是**每日平均值的平均；有效区间规则复用 `LiveSpeedEngine.TryGetSpeedInterval` |
| 费用（API 等价） | 每条响应按命中模型与日期选择价格表；`uncached × input + cached × cachedInput + cacheWrite × cacheWrite + output × outputPrice`；有 tier 的模型按整个 response 的 input 选档。未知价格返回 null，计入「未定价」，绝不按 0 计。只要存在未定价请求，总额前加 `≥` |

以上计数在聚合时一次算好写进 `usage-history.json`；历史窗口读的就是这份行数据，
费用也是扫描当时按内置价目表算好、固化在 `cost_micro_usd` 里的。

其余摘要：`活跃 N 天`（有响应的本地日期数）、`单日最高 M/d`（输入最高日）、
`日均`（费用 ÷ 活跃天数）、`比前一段 ±x%`（等长上一段时间；今天对昨天）。
图表的平均速度轴与卡片使用同一个「测得输出 / 测得时间」口径；没有测速数据的日期
折线断开。

### 1.3 界面

- 入口：「现在」页底部「历史」、「用量」页右上「历史」。独立窗口 900×700，
  可缩放。
- 来源：全部来源 / Codex / DSH；范围：今天 / 昨天 / 7 天 / 30 天 / 90 天 / 今年 /
  全部。没有做参考里的自定义日期选择器。
- 五张摘要卡都带迷你趋势线；主图每天一根按来源堆叠的柱（Codex 青、DSH 紫），
  叠加平均速度折线（右轴）。可切「每日输出 / 费用」。
- 数据来自 1.5 的持久化日报表；打开窗口、切换范围或来源都会先读盘，再按文件游标
  决定要不要回填。摘要、图表与 CSV 都由同一份 `DailyUsageReport` 构建。
- 「导出 CSV」导出当前来源、当前范围的**按日 × 来源**行（`DailyUsageCsv.Build(report)`，
  只输出 `Requests > 0` 的行）：
  `date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests`。
- 底部会说明未定价请求条数与费用口径；页脚写明每日汇总保存在本机、只读结构字段。

### 1.4 与参考的差异

- 参考按文件贡献写 SQLite：为每个文件记 (路径, 大小, mtime)、它拥有的响应 key 哈希和
  逐日贡献，日志还在的文件重读、文件被删后其贡献仍计入；Buoy 也持久化每日汇总，但
  用纯 JSON（`usage-history.json`，schema 1，无新 NuGet 依赖，不是 SQLite），没有每条
  响应 key、也没有按文件拆分的贡献，刷新时按 `(day, source, model)` 整档请求数比较新旧
  （见 1.5.2、1.5.5）。
- 没有做参考里的「单日按来源 / 按模型」切换、图表悬停详情、网络流量、自定义日期；
  模型维度已经写进日汇总，窗口仍然没有用上。
- 价格表来自 Agent Speed 的 MIT 数据（schema 2、基于 v15），并在 2026-12-17 用
  [model-api-prices-2026-12-17.csv](pricing/model-api-prices-2026-12-17.csv) 本地补充到
  **v16（215 个模型，152 条自带解析用例全部通过）**。支持 tiers / periods / offPeak /
  fast / ultrafast / free / unknown。`LiveResponse` 没有 provider、`fast` 与
  1h cache-write 字段，所以 `CostMicroUsd(LiveResponse)` 使用 provider=null、
  fast=false、1h=0。增补细节见 [价格表更新记录](pricing-2026-12-17-update.md)。
- 2026-12-14 的 DSH 模型 `deepseek-v4.1-flash-1214` 在 v16 中已加入 `deepseek-flash`
  的别名（同一档价格），不再按「未定价」处理；此前它不是别名，这也是当时费用卡片
  里大量请求显示未定价的原因。

### 1.5 每日汇总持久化（同日后续更新）

上面 1.1–1.4 记的是当天早些时候的行为；同日晚些时候补上了每日汇总落盘。新的
`Buoy.History`（`src/TokenFloatCross.Core/History/`）负责聚合、合并、保存与读取；
实现细节和接手说明见 [Core/History/README.md](../src/TokenFloatCross.Core/History/README.md)。

#### 1.5.1 文件与 schema

- 文件：`<数据目录>/usage-history.json`，和 `app-settings.json` 同目录。macOS
  `~/Library/Application Support/Buoy/usage-history.json`，Windows
  `%LOCALAPPDATA%\Buoy\usage-history.json`。
- 纯 JSON（紧凑 UTF-8，`schema_version` 当前 `1`），不是 SQLite，也没有新增 NuGet
  依赖。顶层是 snake_case：`schema_version`、`updated_at_ms`（上次落盘时间）、
  `retention_days`（`0` = 永久）、`rows`、`files`（文件游标，见下）。
- `rows` 每行是一档「本地日 × 来源 × 模型」的计数：`day`（`yyyy-MM-dd`，按响应
  `EndMs` 归到结束日）、`source`（`codex` / `dsh`）、`model`（空串 = 日志没给模型）、
  `requests`、`input_tokens`、`cached_input_tokens`、`cache_write_input_tokens`、
  `output_tokens`、`reasoning_tokens`、`measured_output_tokens`、`measured_ms`、
  `cost_micro_usd`、`unpriced_requests`。
- `files` 是上次扫描**成功读取**的会话文件游标：`path`、`source`、`length`、`mtime_ticks`，
  只用来判断要不要重扫，不参与求和。读失败的文件不进游标，会被下次刷新重试。
- 只存计数和游标：没有 prompt、回答或请求 key。`DailyUsageRow.AverageSpeed` 是
  `measured_*` 的派生属性（带 `[JsonIgnore]`），不写入文件；读回时按 measured 字段重算。
- 读取容错：文件缺失、坏 JSON、`schema_version` 不认识都当空快照，下次刷新按现有日志
  重建；负数读成 0、坏日期行忽略。写盘是同目录临时文件 + `File.Move` 原子替换，失败时
  旧文件保持原样。

#### 1.5.2 回填、刷新与合并

- 首次回填：主窗口第一次 `Opened`、首轮 `RefreshAsync` 之后调用
  `App.StartUsageHistoryBackfill()`，立刻在后台 `Refresh` 一次，之后用 10 分钟的
  `DispatcherTimer` 检查文件游标。它只在进程内启动一次；失败只写 `Trace`，不弹窗、不崩。
- 历史窗口打开，以及切范围 / 来源时，都会直接调 `App.UsageHistory.RefreshAsync`（同一组
  设置参数），先 `LoadAsync` 读盘，再 `RefreshAsync`。日志刷新失败（不是取消）时回退到
  已落盘的 snapshot 并显示「日志更新失败：…」，不把已有历史一起弄丢。
- `RefreshAsync` 先 `HistoryLogReader.ListFilesAsync` 只列举候选会话文件（路径、来源、
  长度、mtime），和上次 `files` 游标以及 `retention_days` 比较：
  - 完全一致且没有 `force` → 不读日志，`ScannedLogs = false`，只可能按保留期限裁剪；
  - 不一致 → `ReadAllAsync` 全量扫（`ReadAsync(long.MinValue, long.MaxValue)`，保留
    `HistoryLogReader` 的文件缓存与跨文件 `Key` 去重），`DailyUsageAggregator` 聚合 →
    `DailyUsageMerger` 合并 → `DailyUsageRetention.Prune` → 原子写回，`ScannedLogs = true`。
- 合并以「每个 `(day, source, model)` 行」为单位比较请求数：同一行
  `fresh.Requests >= stored.Requests` 就用 fresh 整行，否则保留 stored 整行；不同 model
  行互相独立，不会因为某一行少就整片保留或整片替换。fresh 里没有的旧行原样保留。
  相等时也用 fresh，价格 / 模型解析修正可以刷新。日志只追加时不会重复计数；源日志
  被删后旧行仍留在历史里。
- 已知限制：没有存每条响应 key，也没有按文件拆分贡献，`files` 只是游标。同一行里既有
  日志被删、又有别处新增时，只能按这一行的总请求数比较取舍，不能精确还原两部分（详见
  1.5.5）。
- 来源开关 `CodexLiveEnabled` / `DshLiveEnabled` 只决定「读不读它的日志」：关闭后不会
  扫它的文件，但已经落盘的该来源日行仍会保留、仍会显示。

#### 1.5.3 保留与清空

- 设置项 `HistoryRetentionDays`（`CrossSettingsStore`），默认 `0` = 永久；设置页档位是
  永久 / 30 / 90 / 180 / 365 / 730 天。`N` 表示保留最近 N 个本地日（含今天），更早的
  行在每次 `Refresh` 时删除；超过 36500 天按 36500 归一。
- 改期限会强制重扫（保留期限也是游标比较的一部分），所以放宽期限且那些日子的日志还在
  时，可以把已裁掉的行回填回来；日志已经没了就回不来。保留期限只动
  `usage-history.json`，不动源日志。
- 「清空历史…」在设置「关于」页，确认按钮是「确认清空并回填」：`ClearAndRefreshAsync` 在
  同一把锁里只删 `usage-history.json` 并重置内存快照，然后 `force` 全量按现有日志重建
  （两步之间不会被定时器 / 历史窗口的刷新插进来）。这是「清空并回填」而不是单纯清屏：
  源日志还在，历史很快又会回来；已删除日志的日子无法恢复。Codex / DSH 的源日志不受影响。

#### 1.5.4 UI 与设置

- 设置「关于」页新增「用量历史与每日汇总」分组：已保存的每日汇总（行数、文件大小、
  更新时间）、「立即更新」、「保留期限」ComboBox（永久 / 30 / 90 / 180 / 365 / 730 天）、
  「清空历史…」→「取消」/「确认清空并回填」。改期限 / 清空后会让已经打开的历史窗口重载。
- 历史窗口的摘要卡、上一段对比、堆叠图与平均速度线，全部由
  `DailyUsageReports.Build(rows, from, toInclusive, sourceId)` 的 `DailyUsageReport`
  构建；CSV 用 `DailyUsageCsv.Build(report)`，与界面共用同一份报告。表头保持旧版
  `date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests`，
  只输出 `Requests > 0` 的日期 × 来源行。
- 旧窗口的行为与范围不变：今天 / 昨天 / 7 / 30 / 90 天 / 今年 / 全部，来源全部 / Codex /
  DSH，摘要卡、上一段对比、堆叠图、平均速度线、费用与未定价提示、CSV。模型维度已经
  落盘，窗口仍然没有单日按来源 / 模型下钻，仍只按日 × 来源展示。

#### 1.5.5 限制

- 合并是逐行（每个 `(day, source, model)`）的整档高水位，没有每条响应 key / 按文件贡献。
  示例：某天某来源某模型已存 A(2 条)+B(2 条)=4；若 A 的日志被删、B 追加到 3 条，
  `fresh.Requests = 3 < 4`，保留 stored，B 新增的 1 条不会记上；若 B 涨到 5 条，
  `5 >= 4`，整行换成 fresh，A 的 2 条贡献就丢了。参考实现的 per-file 贡献在「A 删、
  B 增」时能把两部分都算准，Buoy 不能。
- 费用是扫描时按当时的内置价目表逐响应算好后写进 `cost_micro_usd` 的；之后价目表更新
  不会回头重算旧行，只有触发重扫且该档请求数不少于已存值（fresh 被采用）时才会换新价。
  日志已删除的日子会一直保留旧价。
- 模型维度已落盘，但窗口没有单日按来源 / 模型下钻、图表悬停、自定义日期这些界面功能。
- 单个日志文件读不出来（权限 / IO）时跳过它、其它文件照常统计；它不会进入 `files`
  游标，下次刷新看到游标不一致会重试。若整次刷新抛错（不是单文件 IO），历史窗口退回
  已落盘数据；如果此时再清空历史或文件损坏，就无法从日志重建。未知 schema 或坏 JSON
  同样按空历史处理。

## 2. 5h / 7d 额度的 API 等价上限估算

### 2.1 参考的思路

厂商只给百分比：`p = 100 × U / K`（U 是账号已用，K 是额度）。Agent Speed 用自己
测到的本机花费 `C` 反推 K：

- 因为 `C ≤ U`，所以永远有 `K ≥ 100 × C / p`（下界）；
- 如果只有这台电脑用这个账号，`C ≈ U`，`K ≈ 100 × C / p`；实际还给上限留了误差；
- 百分比有舍入、厂商上报有延迟、窗口开始的部分消费可能漏记：把一次观测换算成 K
  的一个区间，而不是一个点；
- 按 reset 把观测归到同一个窗口实例；实例内用累计段与增量段缩小区间；多个窗口
  按权重投票（越新权重越高，5h 半衰期 2 天、7d 7 天）；下界比上界可信 4 倍；
  取获胜区间的几何均值作为 `≈ K`；
- 置信度看区间宽度和有效证据数量；`p=0` 的当前窗口沿用同 plan / 同窗口类别的
  历史 cap；
- 观测与花费只保留 8 天，窗口内已用金额、上限、百分比置信度按报告结构展示。
  参考还会做账号 key、远程主机、策略计划推断、Claude 多源指纹等，本实现都不做。

### 2.2 Buoy 采用的子集

- 只做 **Codex / ChatGPT 单账号**的 5h 与 7d。
- 观测来源：Codex `token_count` 的 `rate_limits`（`primary` / `secondary` 的
  `used_percent`、`window_minutes`、`resets_at`）以及每次刷新从
  `chatgpt.com/backend-api/wham/usage` 读到的当前窗口快照。当前快照通过
  `currentWindows` 传入，确保显示的是当前重置周期的百分比，而不是日志里最后一次。
- 花费来源：本机 Codex 响应 × API 等价价格。当前窗口从 `ResetAtMs − windowMinutes`
  起算，只用该时段的响应。
- 因为历史观测可能是 8 天前的旧窗口，而那个 7d 窗口的起点可能在 15 天前，估算时
  **传入最近 30 天的响应**；观测本身仍由估算器按 8 天裁切。否则会把半个窗口的
  花费拿去和完整的百分比比较，cap 被估小。
- `QuotaEstimator`（Core/QuotaEstimate）实现了：按 reset 分组、run 压缩、累计与
  增量区间、加权区间投票、几何均值、±2% 的公开区间下限、置信度、`p=0` 沿用历史
  cap、`AtLeast` 仅下界。没有账号 key 持久化、远程主机、Claude、计划推断。
- 若投票得到的 cap 低于当前窗口自己的有效下界（周限刚用到 1% 时，新窗口权重
  0.05 会被旧窗口 0.46 的上界压过），不显示矛盾的旧 cap，改只报 `≥当前下界`。
- 显示：`配额` 页 ChatGPT 区域每个窗口一行——`5h / 7d` 标签、已用百分比、进度条
  （填充为已用，刻度为窗口已过时间）、`US$已用 / ≈上限` 与重置时间。悬停可看
  上限区间、置信度、参与窗口数、未定价响应数；本机花费为 0 但官方已用较高时，
  会说明可能是其他设备也在使用。没有证据时只显示 `US$0 · 上限待估算`，不编数字。
- 只在设置里启用 Codex 本机会话时做估算；否则只显示官方百分比。

### 2.3 2026-12-17 本机实测

- 5h：官方已用 0%；估算上限 `≈US$5.23`（低置信、1 个历史窗口、区间 $4.91–5.58）。
- 7d：官方已用 93%；估算上限 `≈US$6.01`（低置信、1 个历史窗口、区间 $5.74–6.30）；
  当前窗口的本机已用 $0（本地日志最近一次 Codex 使用是 12/10），所以悬停会提示
  账号近期可能也通过其他设备 / 工具使用。
- 参考截图里是 `US$104 / ≈112`：那台机器在这个 7d 窗口内本地测到了约 US$104 的
  API 等价花费，而 93% × 112 ≈ 104，所以两者自洽；本机的花费数据不同，数值自然
  不同，不能直接比较。

## 3. 局限与后续

- 每日汇总已经落盘，但合并不是 per-file 贡献：按每个 `(day, source, model)` 行的请求数
  取高水位，同一行内既有删减又有新增时不能精确还原（见 1.5.5）。也未把 NewAPI /
  WorkBuddy 放进历史窗口。
- 没做自定义日期、图表悬停卡、按来源 / 模型单日下钻、网络流量；模型维度已经随日报表
  落盘，但窗口还没有用上。
- 费用按扫描时价目表固化；价格表更新后不会自动回算旧日汇总，需要触发重扫才会刷新。
- 配额估算只覆盖 ChatGPT 5h/7d；没有持久化观测文件（每次从 Codex 日志重新读）、
  没有账号隔离 / 多设备池化、没有 Claude 的美元估算。
- 价格表基础是 2026-12-11 的 v15，2026-12-17 本地增补为 v16；后续新模型要继续同步。
  价目表本身仍是内置静态表，没有自动同步。

## 4. 截图

![用量历史窗口](screenshots/usage-history.webp)

![配额页的 5h / 7d 估算](screenshots/quota-estimate.webp)
