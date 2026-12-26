# KoiDial（有余）

[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-macOS%20%7C%20Windows-lightgrey.svg)](#系统要求)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4.svg)](https://dotnet.microsoft.com/)
[![Avalonia](https://img.shields.io/badge/UI-Avalonia-8b44ac.svg)](https://avaloniaui.net/)
[![Version](https://img.shields.io/badge/version-1.13.1-informational.svg)](https://github.com/Dream-Tian/koidial/releases)
[![CI](https://github.com/Dream-Tian/koidial/actions/workflows/ci.yml/badge.svg)](https://github.com/Dream-Tian/koidial/actions/workflows/ci.yml)
[![Stars](https://img.shields.io/github/stars/Dream-Tian/koidial?style=flat)](https://github.com/Dream-Tian/koidial/stargazers)

<p align="center">
  <img src="docs/screenshots/koidial.png" width="560" alt="KoiDial 有余，应用图标和深浅色菜单栏预览">
</p>

**AI 编程助手现在生成得多快，今天用了多少 Token，额度还剩多少？** KoiDial 把这些数字放在一个小浮窗里。关闭浮窗后，点击 macOS 菜单栏里的锦鲤，或右键点击 Windows 托盘里的锦鲤，就能查看用量面板。

KoiDial 支持 Codex、Claude Code、Gemini CLI 等 16 种本地会话来源。它从本机日志统计生成速度、用量和 API 等价费用，可按来源、模型和设备查看历史。使用 Codex 官方登录的用户还可以查看 ChatGPT 配额与 5 小时、7 天的额度估算。

<p align="center">
  <a href="docs/screenshots/now-page.webp"><img src="docs/screenshots/now-page.webp" width="504" alt="「现在」页：3 秒输出 216 tok/s，显示今日用量、1 / 2 / 5 分钟曲线和今日实测峰值"></a>
  <a href="docs/screenshots/usage-panel.webp"><img src="docs/screenshots/usage-panel.webp" width="324" alt="深色用量面板，显示近 7 天的成本、请求、Token、缓存命中率和每日趋势"></a>
  <br>
  <sub>主窗口与菜单栏用量面板。本文截图均使用示例数据，点击可查看原图。</sub>
</p>

> **从 Buoy 升级**　1.6.0 起项目更名为 KoiDial（有余）。Buoy 1.5.0 的更新器可能在下载后报告文件被占用。请按[安装说明](#安装)手动升级一次，保留原数据目录和同步文件夹。

## 目录

- [功能](#功能)
- [系统要求](#系统要求)
- [安装](#安装)
- [使用](#使用) · [用量历史](#用量历史) · [配额](#配额) · [设置](#设置)
- [macOS 系统小组件](#macos-系统小组件)
- [数据与隐私](#数据与隐私)
- [从源码运行](#从源码运行)
- [打包](#打包)
- [发版](#发版)
- [许可证](#许可证)
- [反馈](#反馈)

## 功能

- **实时速度（现在）** 从[本机会话](#支持的-agent-来源)读取结构化记录。表盘显示近 3 秒全部已启用来源的合计输出（tok/s），下方 1 / 2 / 5 分钟曲线和今日实测峰值与它同口径。表盘旁显示生成状态、近 1 分钟输入量（含缓存）和今日均速。「现在」页只显示所有来源的合计，不再按来源或会话拆分。
  - 全程均速包含首字等待。生成均速只统计首段输出到结束至少 0.5 秒的有效请求，缺少样本时显示“–”。
  - 进行中的输出只参考同会话同模型的近期实测，以 `≈` 和虚线标出。无新日志 10 秒后估算逐渐降低，满 30 秒停止。今日峰值只统计已完成的实测输出。
  - 只读时间、模型、token 数等结构字段，不读取对话内容。来源按本机自动检测结果启用：只在检测到已安装或使用过时默认开启，设置页会显示检测到的安装 / 数据路径，也可逐一手动开启或关闭。实时速度和用量历史都来自本机会话日志，但按各自口径展示，不会重复相加。
- **用量历史**默认显示最近 7 天。可选今天、昨天、7 / 30 / 90 天、今年或全部，并按来源和设备筛选。切换条件会复用当前快照，点「刷新」可重新检查日志和共享目录。五张摘要卡显示输出、输入（含缓存）、请求、平均速度和费用（API 等值），输出与平均速度还会给出「比前一段」对比。主图可在「每日输出」和「费用」之间切换，按来源堆叠并叠加平均速度折线。下方「用量明细」可按供应商或模型汇总，点表头按请求数、成本、Tokens、命中率、速度或最快速度排序。支持导出当前筛选结果为 CSV。详情见 [用量历史与配额估算](docs/usage-history-and-quota-estimate.md)。
- **多设备同步**在「设备」页设置。各台电脑选择同一云盘文件夹后，用量历史、「现在」页的今日用量、迷你卡片、托盘用量面板和系统小组件会合并可用的日报。同一 ChatGPT 账号还能合并 Codex 配额估算所需的计数。实时速度、今日均速与峰值和托盘提示仍只使用本机数据。单台快照上限为 16 MiB，超限时保留上一份可用文件。
- **同步状态**显示在主窗和历史窗顶部，点击可查看最近检查时间、各台设备的写入时间、异常文件和重试入口。个别文件不可读时会跳过并提示，目录不可用时退回本机。超过 24 小时未改写的远端快照会有提醒，已有记录仍计入。详情见 [多设备用量同步](docs/usage-sync.md)。
- **API 等价价目表**：内嵌 Agent Speed 价格表（v15），用 2026-12-17 的用户 CSV 补充到 v16（新增 Qwen4-Max / Qwen3.8 Plus / Qwen4-35B-A3B、GLM-5.4、Doubao Seed 2.1 三档、MiniMax M4，并给 DeepSeek V4.1 Flash 1214 补上别名），2026-12-21 又为 `codex-auto-review` 补上短 / 长上下文两档价格到 v17（216 个模型），2026-12-24 为 `kimi-k3.2-flash` 补上全上下文统一价到 v18（217 个模型、155 条解析用例）。没有价格的模型仍按「未定价」计数，不按 0 计。见 [价格表更新记录](docs/pricing-2026-12-17-update.md)、[2026-12-21 补充](docs/pricing-2026-12-21-update.md) 和 [2026-12-24 补充](docs/pricing-2026-12-24-update.md)。
- **模型筛选**支持单选、多选和清空。列表汇总本机与已同步设备今日用过的模型，并标明仅在其他设备出现的模型。迷你卡片按选中的模型合计，筛选时显示漏斗图标。托盘提示在本机记录中筛选；用量面板和用量小组件在合并已同步设备后的记录中筛选。「现在」的今日用量始终包含全部模型。清空筛选可自动计入之后出现的新模型。
- **ChatGPT 配额与 5h / 7d 金额估算**默认在检测到 Codex 的 ChatGPT 官方登录时查询。会话日志、标题和登录文件共用 `CODEX_HOME`，未设置时使用 `~/.codex`。如果指定目录缺少有效的 `auth.json`，不会改用其他目录的账号。纯 API Key 登录无法查询。每个窗口显示官方已用百分比、进度条、重置时间和 `US$已用 / ≈上限`。上限根据历史窗口的官方百分比和 API 等价花费估算。同步开启时，只合并账号指纹相同的设备。悬停可看区间与置信度。详见 [用量历史与配额估算](docs/usage-history-and-quota-estimate.md)。
- **Z.ai Start Plan 配额**：启用 ZCode 来源且 ZCode 最近查询过额度时，配额页显示 GLM 模型的一次性 Token 额度、已用百分比、剩余量和到期时间。数据只读自 ZCode 写在本机 `~/.zcode/v2/logs` 的最近一次额度响应，不读取 ZCode 登录凭据，不参与多设备同步；更新依赖 ZCode 自己再次查询。Start Plan 和 GLM Coding Plan 的 5 小时 / 周额度是两套接口，后者尚未支持。
- **系统小组件**：随 macOS `.app` 打包的 WidgetKit 小组件（macOS 14+），使用本地用量历史显示所选时间段的 Token、请求数、模型和 API 等价费用。
- **迷你模式**：双击窗口缩成一张只显示「今日 Token」和 API 等价费用的卡片，再双击回到标准窗口，状态会记住。
- **常驻菜单栏 / 托盘**：macOS 平时只占菜单栏，关窗口不退出。点菜单栏图标（左键或右键）弹出用量面板；Windows 左键打开主窗口、右键弹出用量面板。面板只展示用量：当天 / 近 7 天 / 近 30 天 / 全部四个范围，总成本、总请求数、真实消耗 Tokens、缓存命中率四张摘要卡，以及 Tokens / 请求 / 成本三种指标的随时间趋势；会记住上次的范围和指标，打开期间每分钟刷新一次，点面板外即收起。右上角齿轮打开设置，底部有「轻量模式」「打开主窗口」「退出」。
- **轻量模式**：只保留菜单栏图标，主窗口会被关闭并释放，用量面板按时重新取数并合并可用的同步设备日报，收起后也释放窗口；关掉开关或点「打开主窗口」会重建主窗口并退出轻量模式。该状态会保存，下次启动仍进入轻量模式。轻量模式下没有主窗口，刷新用量面板时仍会同步更新系统小组件快照。
- **窗口切换与快捷键**：有主窗口、设置或用量历史窗口打开时应用临时切成普通应用，Dock 里出现 KoiDial 图标、菜单栏提供「KoiDial」「编辑」「窗口」菜单；⌘, / ⌘H / ⌥⌘H / ⌘Q / ⌘W / ⌘M / ⌘Y / ⌘Z / ⌘C / ⌘V 等标准快捷键可用。窗口菜单动态列出已打开的主窗口、设置和用量历史，另有最小化、缩放、前置全部窗口；关闭 ⌘W 只作用于当前窗口。「隐藏 KoiDial」使用 macOS 隐藏应用语义，重新显示时恢复原窗口；隐藏主窗口后从托盘重新显示会回到「现在」页。
- **外观**：浅色 / 深色、系统默认 / 圆体 / 宋体 / 思源宋体 / 思源黑体 / 楷体 / 等宽七套字体、窗口置顶、贴到屏幕四角之一。思源两款取系统里装的 Noto Serif / Noto Sans SC（macOS 上是 Source Han Serif / Sans SC），没装时退回宋体或系统黑体。macOS 上开启系统材质时，macOS 26 及以上用 Liquid Glass（`NSGlassEffectView`），更早的系统回退 `NSVisualEffectView`。
- **窗口样式** 在「设置 → 外观」中可调整窗口圆角、主窗口不透明度、背景色和文字色。macOS 27 及以上开启系统玻璃材质时，可以单独关闭「点击放大效果」，保留玻璃背景。颜色支持 `#RRGGBB`，留空跟随浅色或深色主题。面板、边框和控件明暗会按底色自动调整，文字色和背景色太接近时会被拒绝。
- **其他**：开机自启、刷新间隔 10 / 30 / 60 / 300 秒、仅窗口可见时刷新。
- **应用内更新**：设置「关于」页会读取更新清单，默认启动后每 24 小时检查一次（可关闭）。发现新版后由用户点击「下载并安装」；应用会下载当前平台的包、校验 SHA-256，再启动安装器或替换 `.app` 并重启。当前未签名构建仍可能触发 Gatekeeper / SmartScreen 提示。详见 [应用内更新](docs/auto-update.md)。

## 支持的 agent 来源

本机实时速度与用量历史目前支持以下来源（参考 [Agent Speed](https://github.com/zoefix/agent-speed) 的读取口径，按 KoiDial 的轻量定位取子集）。环境变量没设时使用括号里的默认目录；所有来源都只读。

启动和打开设置页时，KoiDial 会检查 PATH 与常见安装目录中的 CLI / 应用，以及各来源的数据目录或数据库文件。只有检测到已安装或已经使用过的来源才会默认启用；在设置里手动勾选 / 取消后会固定保存该选择，自动检测不会覆盖。设置页会显示检测到的安装路径或数据路径，未检测到的来源会按路径提示标记。

| 来源 | 读取位置 | 说明 |
| --- | --- | --- |
| Codex | `~/.codex/sessions`、`archived_sessions`、`session_index.jsonl`（`$CODEX_HOME`） | 从 `.jsonl` 与 `.jsonl.zst` 读取用量和额度，从会话索引读取标题 |
| DSH | `~/.dsh/sessions`、`storages/session_projcache/sessions`（`$DSH_HOME`） | 从 zstd 压缩的 JSONL 读取用量，从本地会话缓存读取标题 |
| Claude Code | `~/.claude/projects`（`$CLAUDE_CONFIG_DIR/projects`） | 同一目录里 Claude Desktop 的 Code 会话也按 `entrypoint` 一并读取 |
| Gemini CLI | `~/.gemini/tmp/*/chats`（`$GEMINI_CLI_HOME/.gemini/tmp`） | v0.39+ 的 `.jsonl`；v0.38 及更早的整份 `.json` 快照暂不读取 |
| OpenCode | `~/.local/share/opencode/opencode.db`（`$XDG_DATA_HOME/opencode`） | 只读 SQLite 的 `session_v2` 和 `session_message`，按会话标题和父会话 ID 展示 |
| Kimi Code CLI | `~/.kimi-code/sessions`（`$KIMI_CODE_HOME/sessions`） | TypeScript v2 的 `agents/*/wire.jsonl` |
| Grok Build | `~/.grok/sessions`（`$GROK_HOME/sessions`） | `updates.jsonl`；子 agent 用量已含在父会话里，不重复计 |
| Pi | `~/.pi/agent/sessions`（`$PI_CODING_AGENT_DIR/sessions`） | 也读 `settings.json` 的 `sessionDir` 自定义目录 |
| omp | `~/.omp/agent/sessions`、`~/.omp/profiles/*/agent/sessions` | 含会话的 artifacts 子目录（子 agent） |
| CodeBuddy Code | `~/.codebuddy/projects`（`$CODEBUDDY_CONFIG_DIR/projects`） | 使用与 WorkBuddy 相同的日志格式，独立统计 |
| Qoder CLI | `~/.qoder/projects`、`~/.qoder-cn/projects`（`$QODER_CONFIG_DIR` / `$QODERCN_CONFIG_DIR`） | Claude 格式；Qoder 自带模型默认不写 usage，要设 `QODER_EXPOSE_TOKEN_USAGE=1` 或用自定义模型才计入 token |
| Command Code | `~/.commandcode/projects` | format 3 的 `.jsonl`；更早的 format 1/2 不计 |
| WorkBuddy | `~/.workbuddy/projects` | 国内版，统计本机主会话和子代理，排除云端镜像 |
| WorkBuddy AI | `~/.workbuddy-ai/projects` | 国际版，可独立开关、筛选模型和查看历史 |
| Antigravity | `~/.gemini/{antigravity,antigravity-ide,antigravity-cli}/conversations` | 桌面版、IDE 和 CLI 的 SQLite 会话合并去重，暂不读取旧版加密的 `.pb` 文件 |
| ZCode | `~/.zcode/cli/db/db.sqlite`（`$ZCODE_DATA_BASE_DIR`） | 从 `session` 读取标题和父会话 ID，从 `model_usage` 读取用量 |

WorkBuddy 两个版本按消息 ID 合并同一次请求的多条用量记录。旧版日志缺少请求耗时时，会根据用户输入或工具结果的时间估算起点。Antigravity 只统计已结束且带有用量的模型响应，输入包含缓存，输出包含思考 Token。

ZCode 从本机 SQLite 的 `model_usage` 读取用量，输入已包含缓存，输出包含思考 Token；正在运行的请求不计数，不读取对话正文。`model_usage` 的完成记录会连同标题、压缩等后台调用一起统计。

还没纳入这一版：Cursor、GitHub Copilot CLI、Factory Droid、OpenClaw、Hermes Agent、Devin CLI、Qoder IDE、OpenBitFun、千问 Go 等。参考项目支持的来源比这里多，后续按同样的「目录发现 + 解析器」方式继续加。

## 系统要求

| | 要求 |
| --- | --- |
| macOS | 12 或更高，发布包适用于 Apple 芯片，系统小组件需要 14 或更高 |
| Windows | 10 / 11，x64 |
| 从源码构建 | .NET 10 SDK |

## 安装

在 [Releases](https://github.com/Dream-Tian/koidial/releases) 选择对应平台的安装包。

| 平台 | 安装包 | 安装方式 |
| --- | --- | --- |
| macOS · Apple 芯片 | `KoiDial.dmg` | 打开磁盘映像，将 `KoiDial.app` 拖到「应用程序」。 |
| Windows · x64 | `KoiDial-Setup-<版本>.exe` | 运行安装器。默认安装在当前用户目录，无需管理员权限。 |

### 从 Buoy 或 TokenFloat 升级

1. 在菜单栏或托盘选择「退出」，关掉旧版进程。只关闭浮窗会让程序留在后台。
2. macOS 用户先将旧的 `Buoy.app` 移出「应用程序」作为备份，再放入 `KoiDial.app`。Windows 用户直接运行新版安装器，已通过安装器安装的用户可沿用原安装位置。
3. 打开 KoiDial，在「设置 → 关于」核对版本、历史与本地数据目录。已启用多设备同步的用户，可在「设备」页核对原来的共享路径。无需重命名 `BuoySync` 或重新创建设备。

KoiDial 优先使用已有的 KoiDial 配置。若仅检测到 Buoy 数据，会在旧目录直接读取和保存设置、SQLite 索引、历史与设备 ID。两个目录都有数据时不会自动合并或覆盖。仍支持导入 TokenFloatCross 和 Windows 版 TokenFloat 的旧设置。

GitHub Actions 构建的 macOS 包使用临时签名，未经公证，系统小组件需要使用开发证书在本地重新打包。Windows 安装器未签名。首次打开时系统可能提示验证开发者或发布者，请核对下载来源。

启动后会自动检测本机已安装或使用过的来源，并读取对应会话日志。点工具栏右侧的 ⚙ 可在设置的「来源」页查看检测到的安装 / 数据路径，并手动开启或关闭来源。

## 使用

### 主窗口与迷你模式

- 主窗口默认打开「现在」，表盘显示近 3 秒全部已启用来源的合计输出速度，旁边是生成状态、近 1 分钟输入量和今日均速，下方是 1 / 2 / 5 分钟曲线和今日实测峰值。表盘右侧的「今日用量」显示所有已同步设备的今日输入、输出和请求数；同步关闭或失败时只统计本机。
- 主窗口支持拖动边缘缩放，最小尺寸 560 × 360；放大后字号、表盘、曲线和留白一起按比例放大。迷你卡片保持固定大小。设置窗口（最小 460 × 480）和用量历史窗口（默认并最小 760 × 580）同样支持拖动边缘缩放。
- 「现在」页只显示所有已启用来源的合计，不再提供按来源 / 会话选择；要看按供应商或模型的汇总请打开「历史」窗口。
- 点右上角的关闭按钮，KoiDial 仍留在菜单栏或托盘。刷新按钮会在刷新中旋转，完成后显示 ✓（失败显示 !），悬停可看结果。在用量面板中选择时间范围，点击「Tokens」「请求」或「成本」切换趋势图。点底部的「打开主窗口」可返回浮窗。
- 只想看今日 Token 和 API 等价费用时，双击窗口空白处切换到迷你卡片，再双击卡片即可还原。

<p align="center">
  <a href="docs/screenshots/mini-mode.webp"><img src="docs/screenshots/mini-mode.webp" width="180" alt="迷你卡片显示今日 1284 万 Token 和 17.34 美元的 API 等价费用"></a>
</p>

### 用量历史

点主窗口顶部的「历史」打开独立的用量历史窗口，默认显示最近 7 天。可以按来源和日期筛选，启用[多设备同步](docs/usage-sync.md)后还可以选择设备。点右上角的「刷新」重新检查本机日志和共享目录，点「导出 CSV」保存当前筛选结果。

窗口上方是五张摘要卡。主图可在「每日输出」和「费用」之间切换：彩色柱子按来源堆叠，灰线表示平均速度。悬停某一天可看当天的请求数、费用和平均速度；把窗口放大后，还会列出当天输出量前三的模型（费用图为各来源费用）。

下方「用量明细」可在「供应商」和「模型」两种汇总之间切换，点表头可按请求数、成本、Tokens、命中率、速度或最快速度升序 / 降序排序（默认按请求数从高到低）。「最快速度」与「现在」页同口径：取所选范围内该分组 3 秒实测滑窗的最高峰值；多设备同步时取各设备峰值的最高值，不相加。没有有效测速样本时显示 `—`。

[![用量历史：7 天摘要、按来源堆叠的每日输出图，以及按供应商汇总的用量明细](docs/screenshots/usage-history.webp)](docs/screenshots/usage-history.webp)

[![切到「模型」后的用量明细，按请求数排序，显示 Tokens、命中率、速度和最快速度](docs/screenshots/usage-history-model.webp)](docs/screenshots/usage-history-model.webp)

### 配额

点「配额」查看 ChatGPT 的 5 小时和 7 天用量。进度条显示**已用**百分比，右侧列出重置时间和 API 等价金额。带 `≈` 的金额是根据历史用量估算的上限，悬停可查看估算区间与置信度。

<p align="center">
  <a href="docs/screenshots/quota-windows.webp"><img src="docs/screenshots/quota-windows.webp" width="560" alt="配额页显示 ChatGPT 5 小时已用 32%、7 天已用 83%，以及 Z.ai Start Plan 的剩余 Token 和到期时间"></a>
</p>

图中的 Z.ai Start Plan 是一次性 Token 额度。启用 ZCode 来源且 ZCode 最近查询过额度时，这一栏才会出现。

### 设置

点主窗口或用量面板右上角的 ⚙ 打开设置。首次使用时，在「来源」核对已检测到的安装或数据路径。需要合并多台电脑的用量时，在各台电脑的「设备」页选择同一个云盘文件夹，点「立即同步」后核对设备列表。

<p align="center">
  <a href="docs/screenshots/settings-sources.webp"><img src="docs/screenshots/settings-sources.webp" width="414" alt="来源设置中已勾选 Codex、DSH、Claude Code 和 ZCode，未检测到的来源也可手动开启"></a>
  <a href="docs/screenshots/settings-devices.webp"><img src="docs/screenshots/settings-devices.webp" width="414" alt="设备设置显示两台电脑已同步，可查看快照时间、更改本机名称和选择同步文件夹"></a>
</p>

- **来源**可逐一开关 16 个本机会话来源，同时影响实时速度、用量历史、托盘提示、迷你卡片和系统小组件。
- **通用**可设置刷新间隔、置顶、顶角、迷你模式、开机自启和网络。「系统小组件范围」可选今日、本周、本月、最近 7 天或最近 30 天。
- **外观**可调整主题、字体、圆角、不透明度、背景色和文字色。
- **筛选**可选择迷你卡片、托盘提示、用量面板和用量小组件统计的模型，改完立即生效。
- **设备**可更改本机名称、管理共享文件夹和查看各台设备的同步状态。
- **关于**可检查更新、打开本地数据目录、查看或立即更新每日汇总、设置保留期限，以及清空并回填历史。

#### 通用 → 网络

- **本地代理**只影响 KoiDial 自己的联网请求（ChatGPT 配额读取、token 刷新和更新检查），不会改动系统代理。填 HTTP 代理地址（如 `127.0.0.1:7890`，Clash / Mihomo 的混合端口即可）并勾选后，即使系统代理没开，KoiDial 也会走这个本地代理。代理软件本身需要在运行并开启 HTTP 端口。不勾选或留空时沿用系统代理。
- 关闭**读取 ChatGPT 配额**后，KoiDial 会停止联网查询配额，并在下次成功同步时移除本机快照中的配额明细。每日用量统计和更新检查独立运行。
- **ChatGPT 配额接口**留空时使用官方 `https://chatgpt.com`。自定义接口仅接受 HTTPS，粘贴完整路径时只保留源站。**该站点会收到访问令牌及可用的账号 ID**。核对域名和端口后，仅在信任该站点时勾选确认并保存。旧版自定义地址在升级后需重新确认，更换域名或端口时也需确认。配额请求不跟随重定向，刷新令牌只发往 `auth.openai.com`。

## macOS 系统小组件

在 macOS 14 或更高版本的桌面进入「编辑小组件」，搜索 KoiDial。两种组件都有小号和中号，支持浅色、深色与系统着色。

<p align="center">
  <a href="docs/screenshots/macos-widgets.webp"><img src="docs/screenshots/macos-widgets.webp" width="556" alt="macOS 小号和中号小组件，上排显示今日用量，下排显示 ChatGPT 5 小时剩余 68%、每周剩余 17%"></a>
</p>

- **KoiDial 用量**显示所选时段的 Token 总数、请求数和 API 等价费用。今日视图会显示模型占比，中号还列出输入、输出、平均 RPM/TPM 及最多三个模型的费用。跨多天时用柱状图显示每日总量。启用模型筛选时，标题前会出现筛选图标。部分请求未定价时费用标为 `≥`，全部未定价时显示 `—`。
- **KoiDial ChatGPT 配额**显示 Codex 官方登录各窗口的**剩余**百分比和重置时间。例如，[配额页](#配额)的 5 小时窗口已用 32%，小组件就显示剩余 68%。未收到使用率或窗口已过期时，百分比显示 `—`。

读取离线快照时，标题旁会标明「缓存」。点小组件可打开 KoiDial 并重新取数。主程序会分别通知用量和配额组件更新，连续的用量变化合并到约一分钟一次。切换统计时段、筛选模型或手动刷新时会立即请求更新，实际显示时间由 WidgetKit 调度。开启「仅窗口可见时刷新」后，隐藏主窗口会暂停定时取数。

应用被原地更新后，macOS 的 LaunchServices 里可能还留着旧构建副本的登记，旧的 `KoiDialWidget` 进程也可能还映射着上一版扩展。此时 chronod 会以 `Bundle version did not match; LaunchServices DB may need to be rebuilt` 拒绝新时间线：配额小组件显示空白，用量小组件停在旧值。主程序每次启动都会在后台清理指向旧副本的登记、结束旧的小组件进程、重新登记当前 `.app` 与扩展，并在确实修过东西时重启 chronod、刷新两个组件；安装 / 更新脚本也会结束旧的小组件进程。

主程序在本机回环地址 `127.0.0.1:47821/usage.json` 提供最新快照。接口不可用时，扩展通过只读的 `temporary-exception` 权限读取数据目录下的 `widget-snapshot.json`，兼容已有 Buoy 目录。快照也不可用时会提示打开 KoiDial。

在 macOS 运行 `scripts/check-widget.sh` 可检查刷新策略、C# 和 Swift 的快照兼容性，以及缓存和配额边界。浅色、深色和异常状态预览保存在 `artifacts/preview/widgets.png` 和 `artifacts/preview/widget-states.png`。新版主程序运行时，附加 `--live` 还会验证本机接口。

打包脚本会自动使用钥匙串里的 `Apple Development` 证书签名。WidgetKit 扩展不接受 ad-hoc 签名（会被 AMFI 拒绝并崩溃），所以必须先在 Xcode 里登录 Apple ID 生成开发证书；脚本也支持显式指定身份：

```sh
CODESIGN_IDENTITY="Apple Development: 你的邮箱 (TEAMID)" scripts/package-mac.sh
```

分发给其他机器时需要 Developer ID 签名和公证；本机自用开发证书即可。正式分发前建议去掉上面那条文件回退和对应的 `temporary-exception` 权限，只留回环接口 —— 沙盒加网络权限不需要额外授权，公证也省事。

扩展链接时使用 `_NSExtensionMain` 作为入口（脚本里的 `-Xlinker -e -Xlinker _NSExtensionMain`）。用 Swift 默认的 `@main` 入口时，macOS 26/27 上 `ExtensionFoundation` 会在启动阶段触发 `MainActor.assumeIsolated` 断言而崩溃。

## 数据与隐私

- 新安装的设置、快照和每日汇总放在 `~/Library/Application Support/KoiDial/`（Windows 是 `%LOCALAPPDATA%\KoiDial\`），`app-settings.json` 只存配置，不含用量明细；同目录的 `usage-history.json` 存用量历史的每日汇总（见下）。
- 实时速度、用量历史和额度估算共用本机日志索引。程序只读上表列出的本地数据源。可在「来源」页逐个关闭。会话标题仅用于本机实时显示，不写入用量索引或同步文件。KoiDial 仅读取来源已保存的标题，其中可能包含来源自动截取的首条输入。
- 已有 Buoy 数据时，继续使用 `~/Library/Application Support/Buoy/` 或 `%LOCALAPPDATA%\Buoy\`。在「设置 → 关于 → 本地数据」可打开实际目录。
- `usage-history.sqlite3` 保存读取位置、文件校验摘要、会话状态、请求标识的 SHA-256 摘要、时间、模型、用量和日志中的额度观测。对话正文、提示词和工具输出不会写入索引或上传。首次建立索引时会先备份现有的 `usage-history.json` 到同目录的 `usage-history.json.pre-sqlite.bak`。
- `usage-sync-status.json` 在本机保存上次完整检查的时间和设备、共享目录的匹配值。同步状态只反映本机能看到的快照。
- 多设备同步默认关闭。启用后只由 KoiDial 读写你选择的同步文件夹下的 `devices/device-<本机 uuid>.json`（另在数据目录保存 `device-id.txt`）。启用配额查询且识别到账号时，除每日统计计数和模型 / 来源名外，同步文件还包含用于配额估算的最近 30 天 Codex 响应时间、模型、token 计数、官方额度观测，以及当前账号 id 的 SHA-256 指纹；不含对话正文、原始日志、本机路径、文件游标、token 或账号 id 原文。「现在」页的今日用量、迷你卡片、托盘用量面板和系统小组件会读取共享文件夹里其他设备的每日汇总；实时速度、今日均速 / 峰值和托盘提示仍只使用本机数据；Codex 配额页只合并账号指纹相同的设备。
- 首次索引后，普通日志从断点继续读取，文件监听配合定期检查。源日志被清理后，已保存的本机会话用量仍计入历史。改写、截断或变更的 Codex 压缩归档需要重新读取相应文件。OpenCode 只在成功读取兼容的数据库后替换旧事件。文件缺失、损坏或表结构不兼容时，保留已索引的历史并在下次刷新重试。有效空库按空快照处理。
- 在设置「关于」页管理本机会话历史。默认永久保留，也可只保留最近 30 / 90 / 180 / 365 / 730 天。清空后按现有日志重建，已删除日志的日子无法自动恢复。原始会话日志和一次性迁移备份不受此操作影响。
- 外部网络请求用于 ChatGPT 配额查询、登录令牌刷新和软件更新。自定义配额地址只影响配额查询。系统小组件的回环接口 `127.0.0.1:47821` 只监听本机。
- 更新检查只访问更新清单；只有在用户点击「下载并安装」后才会下载当前平台的安装包并校验清单里的 SHA-256，不上传任何本机数据。下载和安装过程不会修改系统安全设置。

## 从源码运行

需要 .NET 10 SDK。

```sh
dotnet run --project src/KoiDial.Desktop/KoiDial.Desktop.csproj
```

`dotnet run` 起的是普通窗口：菜单栏常驻（不占 Dock）、迷你卡片都可用，但不会有 WidgetKit 扩展和对应的代码签名 —— 系统小组件只随 macOS `.app` 出现。

Dock 隐藏由 `Program.cs` 里的 `MacOSPlatformOptions.ShowInDock = false` 完成：应用平时是菜单栏身份，有可见窗口时 `App.SyncActivationPolicy()` 临时切回普通应用（菜单栏才会显示 KoiDial 的菜单；切换放在窗口显示之前 / 隐藏之后，避免 macOS 重新摆放窗口），窗口全部收起后再切回去。所以 `.app` 和 `dotnet run` 表现一致。**不要**在 `Info.plist` 里加 `LSUIElement`：声明成 UIElement 后 ExtensionKit 会把小组件扩展当成 “restricted or unknown” 忽略掉，小组件库和系统小组件会整块消失。代价是打包版在启动瞬间可能闪过一下 Dock 图标，窗口起来后不占 Dock、也不进 Cmd+Tab。

### 同步和历史检查

运行 `dotnet run --project tests/SyncPerformance -c Release` 可以用模拟数据测量首次读取、重复同步、本机写入及历史区间查询。macOS 可运行 `scripts/check-sync-ui.sh` 在隔离目录中检查筛选、切换日期、离线回退和恢复。详见 [性能验证方法](docs/usage-sync.md#性能验证)。

## 打包

Windows：

```powershell
scripts\package-windows.ps1
```

需要 Windows 上已安装 .NET 10 SDK、[Inno Setup 6](https://jrsoftware.org/isinfo.php) 和 Python 3（用于生成清单）。脚本产出
`artifacts/KoiDial-Setup-<version>.exe`；默认按用户安装到 `%LOCALAPPDATA%\Programs\KoiDial`，不需要管理员权限。

macOS（在 macOS 上执行）：

```sh
scripts/package-mac.sh
```

脚本会发布 `osx-arm64` 自包含版本、用 actool 生成图标、编译并嵌入 WidgetKit 扩展、签名，最后产出
`artifacts/KoiDial.app`、`artifacts/KoiDial.dmg` 和供自动更新使用的
`artifacts/KoiDial-<version>-macos-arm64.zip`。需要 `xcrun`、`swiftc`、`codesign`、Python 3，以及钥匙串里至少一张 `Apple Development` 证书；缺 `swiftc` 时跳过扩展，缺证书时退回 ad-hoc 签名（小组件不可用）。

## 发版

推荐把待发布改动留在工作区，然后用一条命令发版：

```sh
scripts/release.sh patch "面向用户的更新说明" --message "可选的提交标题"
```

脚本会先跑 Core 测试和 Release 构建，再同步下面列出的版本号、递增 widget build 号、把说明写入
`scripts/make-update-manifest.py`，最后提交全部改动、创建附注标签 `v<version>`、推送 `main` 和标签，并打印
GitHub Actions 的 Release 运行链接。`patch` / `minor` / `major` 或具体的 `X.Y.Z` 都可以；`--dry-run`
只预览，发版须在 `main` 上执行。

1. 版本号要一起改：`KoiDial.Desktop.csproj` 的 `<Version>`、`macos-widget/Widget-Info.plist` 的
   `CFBundleShortVersionString` / `CFBundleVersion`（build 号）、`installer/KoiDial.iss` 的默认版本（仅本地无参数编译会用到），以及 README 的版本徽章。
2. 本地验证可以跑 `scripts/package-mac.sh` 和 `scripts/package-windows.ps1`。清单由
   `scripts/make-update-manifest.py` 根据两个平台的产物生成；`--require-all` 要求两个平台的包都在。
3. 可先在 GitHub Actions 手动运行 Release 并输入 `v1.6.0`，该方式只构建和校验产物。准备发布后，在目标提交打版本标签：`git tag v1.6.0 && git push origin v1.6.0`。
4. `.github/workflows/release.yml` 会在标签上构建 macOS 包和 Windows 安装器，生成
   `update-manifest.json`，创建 GitHub Release 并上传 DMG、macOS 更新 zip、Windows 安装器和清单。
   只有**非 pre-release** 的版本才会被 `releases/latest` 指向，应用内检查更新依赖这一点。

签名和公证没有搞定之前，发布说明里最好注明「开发证书签名，首次打开需手动放行」，避免安装的人以为是包坏了。

## 许可证

本项目基于 [MIT License](LICENSE) 开源，Copyright (c) 2026 Dream-Tian。可以自由使用、修改、分发和商用，只需保留版权与许可声明。

## 反馈

问题、建议或新需求请到 [Issues](https://github.com/Dream-Tian/koidial/issues) 提出。反馈时附上系统版本（macOS / Windows）、KoiDial 版本号和是否使用了系统小组件，排查会快很多。
