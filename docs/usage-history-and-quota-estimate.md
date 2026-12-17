# 用量历史与 5h / 7d 配额上限估算

> 2026-12-17 · Buoy 1.3.1 · 参考 Agent Speed 1.11.0

这篇记录两部分实现：独立的「用量历史」窗口，以及 ChatGPT 5h / 7d 额度行里的
API 等价金额和上限估算。参考仓库的完整算法在
`references/agent-speed/spec/QUOTAS.md` 第 10 节与 `spec/METRICS.md` 第 9 节，
本文件只记 Buoy 实际采用的部分和差异。

## 1. 用量历史

### 1.1 数据从哪来

- 只统计**本机会话**：Codex 与 DSH。它们的会话记录带每次请求的开始 / 结束时间、
  模型和 token 数，所以能算「平均速度」与逐条 API 等价费用。
- 不并入 NewAPI（小时汇总、只有总量）和 WorkBuddy（没有请求级时间）——它们仍在
  「用量」页，不混进这个有自己口径的历史窗口。
- 使用 `Core/Live/HistoryLogReader` 重读全部会话文件，而不是实时页的「今日 ∪ 最近
  30 分钟」窗口。支持 `sessions` 与 `archived_sessions`、`.jsonl` / `.jsonl.zst`；
  按文件 (Length, mtime) 缓存，同一实例第二次查询只做过滤（真实日志首扫约 4.4 s，
  缓存后约 0.1–0.2 s）。
- 时间范围按本地日界线分日；响应按 `EndMs` 归属到结束那一天。
- 仍然复用实时页的去重与 fork / 子 agent 复制历史规则，避免同一条响应算两次。

### 1.2 指标口径

| 卡片 | 口径 |
| --- | --- |
| 输出 token | 所选范围内 `LiveResponse.OutputTokens` 之和（代码输出的 reasoning 已在 output 内，不重复加） |
| 输入 token（含缓存） | `InputTokens` 之和，包含缓存读取与缓存写入 |
| 请求 | 响应条数 |
| 平均速度 | 仅用有效测速区间的响应：Σ measured output ÷ Σ measured duration，**不是**每日平均值的平均；有效区间规则复用 `LiveSpeedEngine.TryGetSpeedInterval` |
| 费用（API 等价） | 每条响应按命中模型与日期选择价格表；`uncached × input + cached × cachedInput + cacheWrite × cacheWrite + output × outputPrice`；有 tier 的模型按整个 response 的 input 选档。未知价格返回 null，计入「未定价」，绝不按 0 计。只要存在未定价请求，总额前加 `≥` |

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
- 「导出 CSV」导出当前来源、当前范围的**按日 × 来源**行：
  `date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests`。
- 底部会说明未定价请求条数与费用口径；页脚写明数据只来自本机结构字段。

### 1.4 与参考的差异

- 参考把它存成 SQLite 日汇总（删掉源日志仍保留）；Buoy 目前在打开窗口时从会话
  日志聚合，**尚未持久化每日汇总**。源日志被清理后，这段历史就看不到了。
- 没有做「单日按来源 / 按模型」的切换、图表悬停详情、网络流量、自定义日期。
- 价格表来自 Agent Speed 的 MIT 数据（schema 2、基于 v15），并在 2026-12-17 用
  [model-api-prices-2026-12-17.csv](pricing/model-api-prices-2026-12-17.csv) 本地补充到
  **v16（215 个模型，152 条自带解析用例全部通过）**。支持 tiers / periods / offPeak /
  fast / ultrafast / free / unknown。`LiveResponse` 没有 provider、`fast` 与
  1h cache-write 字段，所以 `CostMicroUsd(LiveResponse)` 使用 provider=null、
  fast=false、1h=0。增补细节见 [价格表更新记录](pricing-2026-12-17-update.md)。
- 2026-12-14 的 DSH 模型 `deepseek-v4.1-flash-1214` 在 v16 中已加入 `deepseek-flash`
  的别名（同一档价格），不再按「未定价」处理；此前它不是别名，这也是当时费用卡片
  里大量请求显示未定价的原因。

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

- 只做 **Codex / ChatGPT 单账号**的 5h 与 7d；不改 Antigravity 的展示。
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

- 没做每日汇总持久化，也未把 NewAPI / WorkBuddy 放进历史窗口。
- 没做自定义日期、图表悬停卡、按来源 / 模型单日下钻、网络流量。
- 配额估算只覆盖 ChatGPT 5h/7d；没有持久化观测文件（每次从 Codex 日志重新读）、
  没有账号隔离 / 多设备池化、没有 Claude 与 Antigravity 的美元估算。
- 价格表基础是 2026-12-11 的 v15，2026-12-17 本地增补为 v16；后续新模型要继续同步。

## 4. 截图

![用量历史窗口](screenshots/usage-history.webp)

![配额页的 5h / 7d 估算](screenshots/quota-estimate.webp)
