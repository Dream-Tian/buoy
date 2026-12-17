# 2026-12-17 价格表更新

用户提供：[model-api-prices-2026-12-17.csv](pricing/model-api-prices-2026-12-17.csv)
（sha256 `dd55d6be88fae150e57c3661db5dab5bb348a09a70ea675ca54d13679dbbf711`）。

内嵌价目表从 Agent Speed v15（2026-12-11，207 个模型，143 条解析用例）更新到
**schema 2 / version 16 / updated 2026-12-17**：215 个模型，152 条解析用例。
所有数字仍按“美元 / 百万 token”的原表口径记录；没有把 CNY 列直接当作 USD。

## 新增模型

| id | 价格（input / cachedInput / output，USD/M） | 来源与备注 |
| --- | --- | --- |
| `qwen4-max` | 1.50 / 0.075 / 4.50 | Qwen4-Max 的 Singapore 国际 USD 档；CSV 备注中的 CNY 10/0.5/30 折算为 1.49/0.07/4.47 |
| `qwen3.8-plus` | 0.48 / — / 1.43 | CSV 只有 CNY 3.2/9.6 折算值；没有缓存价，按表规则等价于 input 价 |
| `qwen4-35b-a3b` | 0.06 / 0.003 / 0.36 | 开放权重模型 API 价，CSV 的 USD 列与 CNY 折算一致 |
| `glm-5.4` | 1.40 / 0.26 / 4.40 | 采用 Z.AI 国际 USD 列表价（CSV 备注中的 USD list）；CSV 主列 CNY 8/2/28 折算为 1.19/0.30/4.17 |
| `doubao-seed-2-1-pro` | 0.89 / 0.18 / 4.47 | ByteDance / 火山引擎；CNY 6/1.2/30 折算，别名 `doubao-seed-2.1-pro` |
| `doubao-seed-2-1-turbo` | 0.45 / 0.09 / 2.24 | CNY 3/0.6/15 折算，别名 `doubao-seed-2.1-turbo` |
| `doubao-seed-2-1-lite` | 0.12 / 0.02 / 0.40 | CNY 0.8/0.16/2.7 折算，文字输入价，别名 `doubao-seed-2.1-lite` |
| `minimax-m4` | 0.80 / 0.05 / 3.10 | 国际 USD 列表价；CNY 5/0.3/20 |

同时新增 `bytedance` provider（ByteDance Volcano Engine / Doubao）。

## 别名与模型名称修正

- `deepseek-flash`：名称从 `DeepSeek-V4.1-Flash-1017` 更新为
  `DeepSeek-V4.1-Flash-1214`，新增 `deepseek-v4.1-flash-1214` 别名。
  [DeepSeek 官方价格页](https://api-docs.deepseek.com/quick_start/pricing/)说明
  2026-12-14 的 1214 更新以 `deepseek-flash` 同一个 id、同一个价格提供。
  此前本机 DSH 日志里的 1214 请求因此只能计入「未定价」，现在会被正常计价。
  本地近 31 天 2,855 条响应的未定价数从 1,215 条降到 0，费用合计 `$14.42`。
- 其余 CSV 中已经存在的模型（OpenAI 4 个、Anthropic 4 个、Gemini 4 个、xAI 2 个、
  DeepSeek 2 个、Kimi 2 个、MiniMax M3.1 Flash 等）价格均与表内一致，未改数字。
  其中 Gemini 4 Carbon 的 12/1 调价与 Gemini 3.8 Flash 的 2027/1/1 调价已经由
  `periods` 表示，Grok 的长上下文翻倍由 `tiers` 表示。

## 与 CSV 主列不一致、未照抄的条目

- **GLM-5.3 Flash**：CSV 是 CNY 0.8/0.23/2.8 折算的 0.12/0.03/0.42；Z.AI 官网
  [2026-12-17 查询](https://docs.z.ai/guides/overview/pricing) 的 USD 列表价是
  `$0.15 / $0.03 / $0.50`，与表内一致，保持原值。
- **Mistral Large 4**：CSV 写 0.70/0.07/2.10（与 10 月的旧促销价接近）；当前
  Mistral 公开价格与表内的 1.36/0.14/4.18 一致，保持原值。
- **Mistral Small 4**：CSV 的 cached 列留空；表里已有官方的 0.015 cachedInput，
  保留更完整的值。
- **Qwen4-Max / GLM-5.4**：如新增表所示，CSV 主列是人民币折算，备注里另有
  USD 国际列表价；按 USD 国际列表价记录（本表一直使用国际 USD 档）。

## 复现与测试

```sh
python3 -m json.tool src/TokenFloatCross.Core/Pricing/prices.json >/dev/null
dotnet test tests/Buoy.Core.Tests/Buoy.Core.Tests.csproj --no-restore -p:NuGetAudit=false
```

`PricingTests` 新增了对 8 个新模型、`deepseek-v4.1-flash-1214` 别名和
DeepSeek 峰/谷时段价格的断言；内置的 152 条价格表解析用例逐条通过。
