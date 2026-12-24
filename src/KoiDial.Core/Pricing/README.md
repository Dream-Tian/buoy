# KoiDial.Pricing — API 等价费用

价格表来自 Agent Speed 的 `spec/assets/prices-schema-2.json`，本地副本为 `Pricing/prices.json`
（schema 2、version 15、updated 2026-12-11，MIT；2026-12-17 本地补充到
version 16，2026-12-21 补充到 version 17，2026-12-24 补充到 version 18、updated 2026-12-24），
解析口径参考其 `METRICS.md` §9 / `ModelResolver.cs`。本目录随 Core 编译成嵌入资源
`KoiDial.Pricing.prices.json`，不联网、不写用户目录。

## 2026-12-17 本地补充（v16）

按 [model-api-prices-2026-12-17.csv](../../../docs/pricing/model-api-prices-2026-12-17.csv)
（用户提供，快照见 [更新记录](../../../docs/pricing-2026-12-17-update.md)）补充了
8 个模型并修正 DeepSeek 1214 别名：

- 新增 `qwen4-max`、`qwen3.8-plus`、`qwen4-35b-a3b`、`glm-5.4`、
  `doubao-seed-2-1-pro/turbo/lite`（新 provider `bytedance`）、`minimax-m4`。
- `deepseek-flash` 的名称更新为 `DeepSeek-V4.1-Flash-1214`，新增
  `deepseek-v4.1-flash-1214` 别名；1200 多条本机 DSH 1214 响应从「未定价」变为可计价。
- 有国际 USD 列表价的（Qwen4-Max、GLM-5.4）按表一贯的 USD 口径使用国际列表价，
  CNY 折算值记在 note；CSV 与官方现价有出入的 GLM-5.3 Flash、Mistral Large 4
  保留表内现有官方价（详见更新记录）。

当时表：207 → **215 个模型**，自带解析用例 143 → **153 条**；`PriceTable.Tests`
会逐条验证。新增模型的费用另由 `PricingTests` 手算断言覆盖。

## 2026-12-21 补充（v17）

按用户提供的价格给 `codex-auto-review` 增加短 / 长上下文两档价（USD / 百万 tokens：
输入 0.20 / 0.40，输出 1.20 / 1.80，缓存读 0.02 / 0.04，缓存写 0.25 / 0.50），
长上下文档为输入超过 272,000 tokens 的整条响应，并移除了原来的 `unknown` 规则。
该版本为 **216 个模型**、153 条解析用例；手算断言见 `PricingTests`，
详细记录见 [更新说明](../../../docs/pricing-2026-12-21-update.md)。

## 2026-12-24 补充（v18）

按用户提供的价格新增 `kimi-k3.2-flash`（Kimi Code 别名 `k3.2-flash`）。全上下文统一价，
USD / 百万 tokens：输入 0.30、输出 1.20、缓存命中输入 0.006（输入价的 2%）、
5 分钟缓存写入 0.30、1 小时缓存写入 0.60（对应 ¥2 / ¥8 / ¥0.04 / ¥2 / ¥4）。
当前表为 **217 个模型**、155 条解析用例；手算断言见 `PricingTests`，
详细记录见 [更新说明](../../../docs/pricing-2026-12-24-update.md)。

## 公共 API：`ModelPriceBook.Default`

```csharp
using KoiDial.Live;
using KoiDial.Pricing;

var book = ModelPriceBook.Default; // 从嵌入的 Pricing/prices.json 解析；出错直接抛异常

// 1) 从本机会话的 LiveResponse 直接算：返回整数 micro-USD（$1 = 1_000_000），免费=0，未知=null
long? microUsd = book.CostMicroUsd(liveResponse);

// 2) 模型解析：hash 命中表内规范 id；未知返回 false
if (book.TryResolve("openai/gpt-6.2-sol-fast", out var m))
    Console.WriteLine($"{m.Id} {m.Provider} {m.Mode} free={m.IsFree}"); // gpt-6.2-sol openai Fast free=False
string? canonicalId = book.ResolveModelId(liveResponse.Model); // 未定价（unknown）→ null

// 3) 需要显式 token 数 / provider / fast 时
var tokens = new PriceTokenCounts(
    Input: 200_000, CachedInput: 100_000, CacheWriteInput: 0, CacheWrite1hInput: 0, Output: 1_000);
long? microUsd2 = book.CostMicroUsd("gpt-6.2-sol", "openai", tokens, endMs, fast: false); // 220_000

// 4) 底层对象（可选；HistoryWindow 已在使用）
var prices = PriceTable.Bundled;
var label = prices.Label(prices.Resolver.Resolve("gpt-6.2-sol-fast", null)); // "gpt-6.2-sol fast"
```

`ModelPriceBook` 的其他成员：

- `public static ModelPriceBook Default { get; }` — 懒加载嵌入资源；缺失/坏 JSON 会抛异常。
- `public bool TryResolve(string? model, out ResolvedModel? resolved)` — 成功时给出 `Id`、`Provider`、`Name`、`Mode`、`IsFree`。
- `public bool TryResolve(string? model, string? provider, out ResolvedModel? resolved)` — 同上，供 freeProviders 本机 provider 用。
- `public string? ResolveModelId(string? model, string? provider = null)` — 规范 id；unknown→null，freeProviders 本机免费模型→`"free"`。
- `public long? CostMicroUsd(LiveResponse response)` — 返回整数 micro-USD；`free=0`，未知/无价=null。
- `public long? CostMicroUsd(string? model, string? provider, in PriceTokenCounts tokens, long? endMs = null, bool fast = false)`。
- `public ModelResolution Resolve(string? model, string? provider = null)`、`public PriceTable Table` — 更底层信息。

`PriceTable` 还暴露 `Schema / Version / Updated / Models / Providers / Normalize / Unknown / Tests`，
`Entry(model, provider)` 返回匹配的 `PriceModel`。`PriceTable.Bundled` 仍保留（现有 HistoryWindow 可直接用）。

## 计价口径（与 Agent Speed METRICS 9 同口径）

- `PriceSet` 的字段单位是 **USD / 百万 token × 1,000,000**，即整数 pico-USD/token；价格表 JSON 数字通过
  `decimal` 精确乘 `1_000_000` 并四舍五入到整数，避免浮点误差。
- 输入分四类：未缓存输入、缓存读取（`cachedInput`）、缓存写入（`cacheWrite`）、1 小时缓存写入
  （`cacheWrite1h`）；缺省规则同 Agent Speed：`cachedInput`/`cacheWrite` 缺省为 `input`，
  `cacheWrite1h` 缺省为 `cacheWrite`。缓存 token 是 `Input` 的子集。
- 长上下文 `tiers` 按整条响应的 `Input` 选择：`input > above` 的最后一个档位替换该条响应的全部价格。
- `periods`（`from <= EndMs < to`）、`offPeak`（UTC 的 `peakUtc` / `peakWeekdays` / `offPeakDates`）、
  `fast` / `ultrafast` 价格按表生效；`free:true` 返回 0；`unknown` 规则或无法解析的模型返回 null。
- 未知模型不会伪造价格；History 页面可以把 `CostMicroUsd(response) is null` 的响应计入
  “未计价请求数/未知价格”提示（对应参考项目的 unprice diagnostic）。

## 模型解析

`ModelResolver` 从 Agent Speed 移植（去除 `Diagnose` 与 Reporting 依赖）。按顺序尝试
exact → custom → route（最后一个 `/`）→ Bedrock / Vertex cloud 形式 → free 后缀 → variant 后缀 →
rewrite → `-fast` / `-ultrafast` → 日期后缀 → modifier 后缀 → dot-hyphen。
`PriceTable.Tests` 保留价格表自带的 143 条解析用例，测试逐条验证。

## 限制

- `LiveResponse` 没有 provider / fast / cacheWrite1h 字段：`CostMicroUsd(LiveResponse)` 传 provider=null、fast=false、
  cacheWrite1h=0。需要这些能力时请调用带显式参数的 `CostMicroUsd(model, provider, tokens, endMs, fast)`。
- 只内置这一份静态价格表；没有每日从 GitHub 同步/校验价格表的功能（KoiDial 目前不做）。
- 价格是“按官方 API 列表价的等值”，不是账单，不包含订阅折扣、余额、汇率兑换。

## 测试

`tests/KoiDial.Core.Tests/PricingTests.cs`：内置表加载、155 条 resolver 用例、`ModelPriceBook` 手算
gpt-6.2-sol（200k 基础档 $0.22 / 300k 跨 272k tier $0.885）、272k 边界、gpt-6.2-astra $0.232、
free=0 / unknown=null、大小写/route/-fast/-ultrafast/alias、缺省 cachedInput/cacheWrite、100M clamp、
off-peak、`LiveResponse` 重载、v16 新增模型与 1214 别名，以及 v17 的 `codex-auto-review`
短 / 长上下文价格，以及 v18 的 `kimi-k3.2-flash` 五类价格和两种缓存写入 TTL。
