# KoiDial.QuotaEstimate — Codex 5h / 7d 额度上限估算

参考 Agent Speed `QUOTAS.md` §10 / `CapVote.cs` 的**只做 Codex**简化实现：
用历史额度观测与 API 等价 spend 给未知额度上限 K 投票，算出 `US$… / ≈$…` 这种展示数据。
估算器本身是单账号纯函数；多设备同账号数据的合并由 Desktop / UsageSync 层完成，
合并后的 observations / responses 每次传入。**不写任何磁盘文件**。

## 用法

```csharp
using KoiDial.Live;
using KoiDial.Pricing;
using KoiDial.QuotaEstimate;

var prices = PriceTable.Bundled;
var history = new HistoryLogReader();                 // KoiDial.Live
var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var read = await history.ReadAsync(nowMs - 30L * 24 * 3600 * 1000, nowMs + 60_000);
// read.QuotaObservations: IReadOnlyList<LiveQuotaObservation>
// read.Responses:          IReadOnlyList<LiveResponse>（近 8 天 + 今天的 spend）

// 当前窗口：必须从 ChatGptQuotaClient 的实时值构造（否则 latest 观测可能停留在最后一次 Codex 日志）
var currentWindows = new List<LiveQuotaObservation>();
if (chatGpt.Primary is { } p)
    currentWindows.Add(new LiveQuotaObservation(
        "codex", (int)(p.WindowSeconds!.Value / 60), p.UsedPercent!.Value,
        p.ResetAtUnixSeconds!.Value * 1000, nowMs, chatGpt.PlanName));
// Secondary 同理

var rows = new QuotaEstimator(prices).Estimate(read.QuotaObservations, read.Responses,
    nowMs, currentWindows: currentWindows);
```

不传 `currentWindows` 时，用每个 `(SourceId, WindowMinutes)` 最新的、带 reset 的观测（`LatestWindows`）。

## 返回：`QuotaWindowEstimate`

| 字段 | 含义 |
| --- | --- |
| `SourceId`, `WindowMinutes`, `WindowSeconds` | 来源与窗口；`WindowSeconds = WindowMinutes * 60` |
| `UsedPercent` | 调用方给的 **厂商** 百分比，原样返回（不做实时百分点外推） |
| `ResetAtMs` | 窗口重置时间（Unix ms） |
| `Plan` | 厂商套餐字符串（原样返回；参与类别键时 trim + 小写） |
| `UsedUsd` | 调用方传入数据在这个窗口实例内 `[ResetAtMs − WindowMinutes, now]` 的 API 等价费用（USD）。单机时为本地，多设备合并时为同账号合计；按分钟桶“相交”口径 **C⁺**，略保守 |
| `UnpricedRequests` | 同一窗口内算不出价格的响应数（不计入 UsedUsd） |
| `CapUsd?` | 上限估计的几何均值；**没有证据时为 null**，不编造 |
| `LowUsd?`, `HighUsd?` | 参考实现的公开区间（cap 的 98%～102% 与投票区间取并）；无 cap 只有下界时 High=null |
| `Confidence` | `EstimateConfidence`: `None` / `Low` / `Medium` / `High` |
| `Windows` | 参与投票的窗口实例数（权重 ≥0.05） |
| `AtLeast` | 只有下界：`CapUsd == null && LowUsd != null && Confidence != None` |
| `DeviceCount` | 调用方合并的同账号设备数；估算器默认 1，仅用于展示口径，不参与投票计算 |

只有 `Confidence == None` 时所有 cap 字段为 null。`AtLeast` 时界面可显示 `≥ $LowUsd`，不要显示 `/ ≈$…` 的 cap。
若只有旧窗口观测而没有当前窗口：`UsedPercent` 等用传入的 current；没传时可能与真实当前不符，所以推荐传。

## 算法（简化自 QUOTAS 10.1–10.6）

1. 观测按 `(SourceId, WindowMinutes, Plan)` 分 cap 类；只保留最近 8 天（`KeepMs`），`ResetAtMs=null` 跳过。
2. 同类的观测按 reset 分组：reset 在 2 分钟内的属于同一“窗口实例”。`S=max R − window`，
   `S⁺=min R − window`；若 5h 窗口 reset 是整点，`S⁺` 再多提前 1h。超出
   `[S⁺−1min, R+1min]` 的观测丢掉。
3. 连续相同 `UsedPercent` 组成 run；由分钟桶 spend 计算累计段（`C⁻` 只算完整落入的分钟，
   `C⁺` 算相交分钟）以及间隔 ≥ `max(3q,10)` 个百分点的锚点之间增量段（最多 32 对）。
   `q` 是百分比分辨率（整数→1，1 位→0.1，其余→0.01）；用 `p±q` 处理厂商取整的不确定。
4. 一个实例的区间 `[L,H]` 取所有有效下界最大、不小于 L 的最小上界；累计下界压过增量上界时只用增量。
   权重 = `min(1, pMax/20) × 0.5^(age/halfLife)`，5h 半衰期 2 天、7d 7 天；低于 0.05 不参与。
5. `CapVote` 在区间端点/区间上做加权区间投票（有界区间漏判扣 1、越上界扣 0.25）；得到 `[Klo,Khi]`。
   cap=`sqrt(Klo*Khi)`，若 Khi=∞ 则没有 cap 只有下界。置信度按区间宽度、支持权重、窄窗口数计算
   （High 需要 ≥2 个窄实例且支持权重 ≥1.5）；新近很窄的两个实例可把更早的偏高下限剔除（`AfterCut`）。
6. `p=0`（或 p=100）的当前窗不会生成新的区间，但**同一 Plan/窗口类的历史 cap 照样被保留**：
   所以 0% 的新窗口仍能显示 `≈$17.70` 的估算（对应参考截图里 5h 0% 仍显示 cap 的行为）。
7. 如果加权投票得到的 cap 低于**当前窗口自己**的有效下界 `L`（例如周限刚用到 1%，
   新窗口权重只有 0.05，而旧窗口上界还占 0.46），KoiDial 不显示这个自相矛盾的旧 cap，
   改为只报 `≥L`（`AtLeast`）；公共的加权投票公式不变，等新窗口证据足够多时自然恢复 cap。

## 限制 / 诚实边界

- 只做 Codex（`LiveQuotaObservation.SourceId="codex"`）；不做 Claude、远程主机、多账号 HMAC 键、日报/上报表。
- 不做实时百分比外推（`LivePercent`）与 plan 推理；`UsedPercent` 只透传。
- 没有持久化 JSON 文件：调用方保存 observations 并传入即可；无需跨调用保存实例 interval。
  文件/缓存由 `HistoryLogReader` 负责。
- `LiveQuotaObservation` 没有个别来源的 `tLo`（参考实现是“这条 token_count 所跟随的 response 开始时间”），
  这里用 run 的最后一个 `ObservedMs` 作近似；`UsedPercent` 只有 double，分辨率由数值推断（丢失原始文本精度）。
  估算器不读取账号 / 设备身份；同账号设备的数据由调用方按账号指纹合并后传入。
  没有做 `λ` 之外的特殊滞后；`UsedUsd` 是保守的分钟桶上界，不是账单。
- 参考实现的 `QuotaWindowEstimate.LivePercent`、`PlanInferred`、`Coverage` 等未实现；见字段表为准。
- 观测过旧（>8 天）会被丢弃；如果 `CurrentWindows` 来自当前 quota API，`UsedUsd` 的 start 由当前 Reset 计算。
- 不能把本地 Claude/远程 spend 算入 ChatGPT 的额度；没有历史观测时 `CapUsd=null`，仅显示用量/比例。

## 测试

`tests/KoiDial.Core.Tests/QuotaEstimateTests.cs`：5h 清洁窗口 cap≈$100、`p=0` 当前窗沿用同 `(plan,window)` 历史 cap、
无证据返回全 null、加入 priced/unknown 响应后 `UsedUsd`/`UnpricedRequests` 变化、两个窄窗口 → High、
只有下界 → `AtLeast=true`、旧上界压过新窗口下界时改为 `AtLeast`。
