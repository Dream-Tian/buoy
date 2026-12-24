---
name: koidial-pricing-update
description: Use when the user gives new or changed model API prices and asks to configure or update KoiDial's bundled price table in this repository (e.g. “kimi-k3.2-flash 的价格，配置下”). Covers USD normalization, prices.json entries and aliases, resolver cases, PricingTests, price table version/count/docs updates, and validation. Not for a release.
---

# KoiDial 价目表更新

用户给出模型价格时用这个流程。目标是把价格加进仓库里的内嵌 API 等价价目表并补齐测试和文档。
不要 commit、push、tag，也不要改应用版本号（发版交给 `koidial-release`）。以下路径都相对仓库根。

## 快速入口

- 唯一价格数据源：`src/KoiDial.Core/Pricing/prices.json`（编译时嵌入，不是用户目录配置）。
- 手算断言：`tests/KoiDial.Core.Tests/PricingTests.cs`。
- 最近一次完整样例：`docs/pricing-2026-12-24-update.md`；`prices.json` 里的 `kimi-k3.2-flash`
  和 `PricingTests` 的 `Kimi_k3_2_flash_uses_flat_prices_and_both_cache_write_ttls` 可直接照抄结构。
- 先用 `git status --short` 看工作区，只改本次价格相关文件。

## 1. 把价格落到正确字段

价目表 `currency` 是 USD，所有数字是 **USD / 百万 token**。用户给的人民币价格放 `note` 或
更新说明，不要写进 `prices`。如果用户只给 CNY，按官方 USD 价优先；只能换算时记下汇率和算法。

| 用户说法 | `prices` 字段 |
| --- | --- |
| 输入 / 未缓存输入 | `input` |
| 缓存命中输入 | `cachedInput` |
| 缓存写入（5 分钟） | `cacheWrite` |
| 缓存写入（1 小时） | `cacheWrite1h` |
| 输出 | `output` |

计价口径要记住：

- `cachedInput` 和 `cacheWrite` 都是 `Input` 的子集：`uncached = Input − CachedInput − CacheWriteInput`。
- 1 小时写入是 `CacheWriteInput` 的子集；测试时同时传 `CacheWriteInput: 总写入` 和
  `CacheWrite1hInput: 其中 1h 的部分`。
- 缺字段的默认：`cachedInput` / `cacheWrite` 回退 `input`，`cacheWrite1h` 回退 `cacheWrite`。
  用户没给就留空，不要凭空编 1h 价格。
- JSON 转成 `PriceSet` 后是整数 micro-USD / 百万 token（JSON 数字 × 1,000,000）；
  `CostMicroUsd` 的返回值单位是 micro-USD。例如 $0.30/M、1M tokens → 300,000。
- 全上下文统一价直接写 `prices`，不要造 `tiers`；有长短上下文档位才用 `tiers`，
  `above` 是严格 `>`，命中后整条响应换档。`periods` / `offPeak` 同理按需加。

## 2. 查 ID、provider 和别名

- canonical id 用用户给的 API 模型 id（如 `kimi-k3.2-flash`），`provider` 要与现有
  provider 键一致（Kimi 是 `moonshot`）。
- 官方客户端常另有短 id（如 Kimi Code 的 `k3.2-flash`），确认后放进 lowercase `aliases`；
  没有依据不要猜别名。
- 在 `prices.json` 搜该 id / 别名的 `unknown` 规则和 `expect: "unknown"` 用例，清理旧规则；
  检查 `id`、`aliases` 全局不重复。
- 新 provider 还要在 `providers` 里补 `{ "name": "...", "url": "..." }`。

## 3. 改 `prices.json`

1. 在对应 provider 块顶部加一个 model 对象。字段照此结构：

   ```json
   {
     "id": "kimi-k3.2-flash",
     "provider": "moonshot",
     "name": "Kimi K3.2 Flash",
     "status": "current",
     "prices": {
       "input": 0.30,
       "cachedInput": 0.006,
       "cacheWrite": 0.30,
       "cacheWrite1h": 0.60,
       "output": 1.20
     },
     "aliases": ["k3.2-flash"],
     "source": "https://platform.kimi.ai/docs/guide/kimi-k3-2-flash-quickstart",
     "checked": "2026-12-24",
     "note": "用户提供……对应 ¥2/¥0.04/¥2/¥4/¥8；缓存命中为输入价的 2%。"
   }
   ```

   `source` 用官方定价 / 模型页，没有就 `"user-provided"`；`note` 写清来源日、人民币口径和别名依据。
2. 顶层 `version` 加 1，`updated` 和该条 `checked` 写今天（Asia/Shanghai）；
   `_comment` 里的 version、日期、更新说明链接也要同步改。
3. 在 `tests` 末尾加 canonical id 和别名两条 resolver 用例：

   ```json
   { "model": "kimi-k3.2-flash", "expect": "kimi-k3.2-flash" },
   { "model": "k3.2-flash", "expect": "kimi-k3.2-flash" }
   ```

用 Python 读一次，核对计数并查重复（不要把整份十几万字符的 JSON 打出来）：

```sh
python3 - <<'PY'
import json
d = json.load(open('src/KoiDial.Core/Pricing/prices.json'))
print(d['version'], d['updated'], len(d['models']), len(d['tests']))
keys = {}
for m in d['models']:
    for k in [m['id'], *m.get('aliases', [])]:
        if k in keys: print('DUP', k, keys[k], m['id'])
        keys[k] = m['id']
print(keys.get('k3.2-flash'))
PY
```

## 4. 加手算测试

在 `tests/KoiDial.Core.Tests/PricingTests.cs`：

- 开头的 `Bundled_price_table_loads_and_has_expected_models` 断言 `Version`、`Updated`、
  `Models.Count` 都要同步。
- 新增一个 `[Fact]`：`table.Entry(id, provider)` 取 `Name`，用
  `ModelPriceBook.Default.ResolveModelId(alias)` 验别名；直接断言
  `model.Pricing!.Base.Prices` 的五个整数值（JSON × 1,000,000）；再做一个混合
  `PriceTokenCounts` 手算，覆盖 5m 与 1h 两种缓存写入。无 tier 时再 `Assert.Empty(...Tiers)`。
- `PriceTokenCounts` 的参数顺序是 `(Input, CachedInput, CacheWriteInput, CacheWrite1hInput, Output)`；
  用命名参数避免错位。`LiveResponse` 重载不带 provider、fast 和 1h 字段，测 1h 必须用
  `CostMicroUsd(model, provider, tokens)` 显式重载。

当前样例（`kimi-k3.2-flash`）的混合断言：`Input=1,000,000, CachedInput=200,000,
CacheWriteInput=100,000, CacheWrite1hInput=40,000, Output=100,000` →
`700,000×$0.30 + 200,000×$0.006 + 60,000×$0.30 + 40,000×$0.60 + 100,000×$1.20 = $0.3732`
→ `373_200` micro-USD。

## 5. 更新版本注释、计数和文档

不要照抄文档里的模型数 / 用例数，用上面 Python 的 `len` 结果（以前就少记过 1 条）。用旧版本号
grep 找全——通常要改：

- `src/KoiDial.Core/Pricing/PriceTable.cs`、`ModelPriceBook.cs` 的 XML 注释里的 version / 日期；
- `src/KoiDial.Core/Pricing/README.md`：加 `## YYYY-MM-DD 补充（vN）` 一节，更新模型数、用例数、
  测试说明；
- `README.md` 的「API 等价价目表」bullet、`docs/koidial-2-redesign.md` 的金额条、
  `docs/usage-history-and-quota-estimate.md` 的价目表段落与「限制」；
- `src/KoiDial.Core/Pricing/THIRD_PARTY_NOTICES.md`；
- 新增 `docs/pricing-YYYY-MM-DD-update.md`：旧→新 version / 日期 / 模型数、价格表（USD 与 CNY）、
  provider / 别名、来源和手算断言说明；照 `docs/pricing-2026-12-24-update.md` 的结构写。

只改描述「当前表」的地方；历史更新说明不改写（除非发现确定的旧计数错误，这次曾把 152 校正为 153）。
**不要**动 `KoiDial.Desktop.csproj`、installer、widget plist 或 `scripts/make-update-manifest.py`——
那些是发版版本号，不是价目表版本。

## 6. 验证

本机 `dotnet` 不在 PATH；用 `$HOME/.dotnet/dotnet`，并把 CLI home / 包缓存指到工作区：

```sh
python3 -m json.tool src/KoiDial.Core/Pricing/prices.json >/dev/null
DOTNET_ROOT="$HOME/.dotnet" DOTNET_CLI_HOME="$PWD/.dotnet-home" NUGET_PACKAGES="$PWD/.nuget/packages" \
  "$HOME/.dotnet/dotnet" test tests/KoiDial.Core.Tests/KoiDial.Core.Tests.csproj --no-restore \
  -p:NuGetAudit=false --nologo --filter FullyQualifiedName~PricingTests
git diff --check
```

快速 PricingTests 通过后，去掉 `--filter ...` 再跑全量 Core tests（2026-12-24 时是 297 个），最后
`git diff --stat` / `git diff --check` 复核。回报用户：新增的五个价、alias、vN 与模型/用例数、测试结果。

如果用户此前已经用旧价表记录过该模型的请求：费用在扫描时固化，升级价目表**不会自动回算**；
要提醒在对应设备触发「清空并回填」（多设备同步时那台设备重扫后才会更新）。
