# 多设备用量同步

> 已经在使用 BuoySync 的用户请保留原文件夹。KoiDial 继续使用已有设备 ID 和共享路径，下面的 KoiDialSync 只作为新安装的示例。

KoiDial 的多设备同步把每台电脑自己的每日用量汇总放进一个由用户选择的共享文件夹。最省事的用法是
在 Windows 和 macOS 都装 OneDrive，登录同一个 Microsoft 账号，在 OneDrive 里建一个
`KoiDialSync` 文件夹，然后在两台 KoiDial 的设置 →「设备」页选择同一个文件夹。

## 设置步骤

1. Windows 和 macOS 都安装 OneDrive 并登录同一账号。个人免费账号有 5 GB 空间，KoiDial 的
   快照很小，一般不需要 Microsoft 365 会员。
2. 在 OneDrive 根目录新建 `KoiDialSync`（名字随意），等两台电脑都出现这个文件夹。
   OneDrive 的 Files On-Demand 建议把该文件夹设为「始终保留在此设备」，离线时也能读。
3. 两台电脑都打开 KoiDial → 设置 →「设备」：
   - 确认「本机名称」（默认是机器名，可以改成「MacBook」「办公室 Windows」）；
   - 点「选择文件夹…」，选择刚才的 `OneDrive/KoiDialSync` 或它在 Mac 上的
     `~/Library/CloudStorage/.../KoiDialSync` 等实际本机路径；
   - 等状态显示「已同步 N 台设备」。
4. 打开用量历史，在「来源」旁的下拉框里选择「全部设备」或某一台设备。
5. 若要让「配额」页的 `已用 / ≈上限` 也计入另一台电脑，两台都需要更新到包含
   Codex 配额同步的版本，并在 Codex 中登录**同一个 ChatGPT 账号**。

两台电脑不必同时在线：本机先写快照，OneDrive 会在之后同步；下次 KoiDial 刷新时会重新读取目录。
如果目录不可访问（OneDrive 未运行、占位文件未下载、目录被移动），历史窗口仍显示本机数据并在
底部提示同步失败。

## 只同步什么

共享文件夹结构：

```text
KoiDialSync/
  devices/
    device-<本机-uuid>.json
    device-<另一台-uuid>.json
```

每个 JSON 是一个 `UsageSyncSnapshot`：

```json
{
  "schema_version": 1,
  "device_id": "…",
  "device_name": "MacBook",
  "revision": 42,
  "updated_at_ms": 0,
  "timezone_offset_minutes": 480,
  "rows": [ /* day、source、model、token、请求、测速、费用等每日计数 */ ],
  "quota": {
    "account_key": "<ChatGPT 账号 id 的 SHA-256>",
    "spend": [ /* 最近 30 天 Codex 响应的 end_ms、model 与 token 计数 */ ],
    "observations": [ /* 官方额度窗口的 used_percent、窗口长度、reset、时间、plan */ ]
  }
}
```

- **只写每日汇总**：行内容就是本地 `DailyUsageRow`，按日 × 来源 × 模型；不写 prompt、回答、
  工具输入输出、会话正文、本机路径或文件游标。原始日志和 SQLite 索引完全留在各台设备。
- **配额附加块**：`quota.spend` 只为额度估算携带最近 30 天 Codex 响应的结束时间、模型名和
  token 计数，**不带响应 key、会话、项目路径或文本**；`quota.observations` 是 Codex 日志里的
  官方额度窗口观测（百分比、窗口长度、重置时间、观测时间、plan）。`quota.account_key` 是当前
  ChatGPT 账号 id 的 SHA-256，只用于判断两台设备是否同一账号，不上传原始账号 id 或 token。
  没有官方登录或没有新版配额数据时 `quota` 为 `null`，其他设备的配额页会提示仍只按本机估算。
- **每台设备只写自己的文件**：设备 id 是随机 UUID，第一次启动时保存在应用数据目录的
  `device-id.txt`，不随普通设置清空而改变。每台设备只写 `devices/device-<自己的 id>.json`，
  不会两台电脑同时改同一个文件。
- **快照覆盖**：每次写入本机完整日报表（不是追加日志），`revision` 只在同一设备内递增；
  内容没变化时不写入。清空 / 重建历史或收紧保留期限后，下一次快照会反映删除结果。
- **只读视图合并**：其他设备快照只参与历史窗口的展示，不写回本机 `usage-history.sqlite3`，
  也不会把合并后的行重新上传造成重复计数。
- **同一设备多份文件**：OneDrive 冲突副本（文件名不同、`device_id` 相同）按 `revision` 最大
  的一份为准；无法解析的 JSON 会跳过并计入状态里的「文件无法读取」。

## 界面口径

- **用量历史**：默认「全部设备」，可在「设备」下拉框选择本机或某一台设备。摘要卡、图表、
  上一段对比和 CSV 导出都跟着所选设备与来源筛选走。
- **「现在」页实时速度**：仍只读本机会话日志，没有多设备实时速度；随所选来源 / 会话变化的
  今日均速、峰值和今日输出列也仍是本机数据。
- **「今日用量」和迷你卡片**：合并全部已同步设备的今日汇总（同步关闭、失败或没有其他设备时
  只统计本机）。「今日用量」不随「现在」页的来源 / 会话选择变化。托盘提示和系统小组件仍只读
  本机历史，不跟随历史窗口的设备筛选。
- **Codex 配额**：官方已用百分比和重置时间本来就是账号级数据，不按设备相加。估算
  `已用 US$ / ≈上限` 时，如果多设备同步已开启、两端都有新版配额数据且 `account_key`
  相同，会合并各设备的 Codex 花费与额度观测；只合并同一账号指纹的设备，不同账号的
  设备不会进入同一份估算。页面会显示合并了几台设备；若同步失败、另一台是旧版、
  账号不同或无法识别账号，备注会显示按本机估算，悬停提示会说明上限可能偏低。
  远端配额快照的 `updated_at_ms` 超过 24 小时未更新时仍会参与合并（其中的旧窗口观测
  仍然有效），但备注会提醒该设备的最近花费可能未计入、上限可能偏低。

跨时区的两台设备目前按各自的本地日 `day` 合并；快照会带 `timezone_offset_minutes`，但界面
还没有按查看者时区重分桶。跨时区合并时同一天的含义可能略有偏差。同步快照里的统计计数也不是
端到端加密的，能看到 OneDrive 文件夹的人可以看到这些计数；需要更高隐私时可后续加口令加密。

配额同步还有两个边界：

- 同一台设备如果最近 30 天内切换过 ChatGPT 账号，历史 Codex 响应没有账号编号，旧账号的
  花费可能被归到当前账号的 `quota` 块中。账号指纹只能隔离“两台设备当前登录的是否同一账号”，
  不能拆分单机历史里的旧账号用量。
- 需要两台设备都更新到支持 `quota` 的版本；旧版设备仍可同步每日汇总，但配额页仍按本机
  估算，悬停提示会说明可能偏低。

## 移除设备

在设置 →「设备」的已发现设备列表里，非本机设备旁有「移除」。它只会从这个共享文件夹删除该设备
的所有快照文件（包括冲突副本），不会碰到那台设备的本机数据。如果那台设备还在并重新同步，它会
再次出现。

## 相关实现

- 核心快照与文件读写：`src/KoiDial.Core/History/UsageSync.cs`
- 应用级同步状态与定时刷新：`src/KoiDial.Desktop/App.axaml.cs`
- 设置页「设备」：`src/KoiDial.Desktop/SettingsWindow.axaml(.cs)`
- 历史窗口设备筛选：`src/KoiDial.Desktop/HistoryWindow.axaml(.cs)`
- 核心测试：`tests/KoiDial.Core.Tests/UsageSyncTests.cs`
