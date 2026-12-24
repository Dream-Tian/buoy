# 2026-12-24 价格表更新

用户提供了 Kimi K3.2 Flash（`kimi-k3.2-flash`）的价格。内嵌价目表从
**schema 2 / version 17 / updated 2026-12-21** 更新到
**schema 2 / version 18 / updated 2026-12-24**：217 个模型，155 条解析用例
（新增 model id 与 Kimi Code 别名两条）。

## `kimi-k3.2-flash`

价格单位均为美元 / 百万 token；表中同时列出用户给出的人民币价格：

| 项目 | 字段 | USD / 百万 token | CNY / 百万 token |
| --- | --- | ---: | ---: |
| 输入（未缓存） | `input` | $0.30 | ¥2 |
| 缓存命中输入 | `cachedInput` | $0.006 | ¥0.04 |
| 缓存写入（5 分钟） | `cacheWrite` | $0.30 | ¥2 |
| 缓存写入（1 小时） | `cacheWrite1h` | $0.60 | ¥4 |
| 输出 | `output` | $1.20 | ¥8 |

这是 1M 上下文的统一价，没有长短上下文档位。缓存命中价为输入价的 2%；
5 分钟缓存写入与输入同价，1 小时缓存写入为输入价的 2 倍。

Kimi Code 里的模型 id 是 `k3.2-flash`，已加入 `aliases`；API 模型 id 为
`kimi-k3.2-flash`，provider 为 `moonshot`，`status` 为 `current`。价格来自
用户 2026-12-24 提供，并与 [Kimi API 平台模型页](https://platform.kimi.ai/docs/guide/kimi-k3-2-flash-quickstart)
公布的口径一致。

`PricingTests` 新增了 `kimi-k3.2-flash` 五类价格的手算断言（含 5 分钟 / 1 小时
两种缓存写入 TTL），以及 `k3.2-flash` 别名的解析用例。

另外，v16 / v17 的文档把表内解析用例数误记为 152 条（实际为 153 条），本次已一并校正。
