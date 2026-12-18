# 多设备用量同步

> 2026-12-18 · 需要 Windows / macOS 新版本 Buoy

Buoy 的多设备同步把每台电脑自己的每日用量汇总放进一个由用户选择的共享文件夹。最省事的用法是
在 Windows 和 macOS 都装 OneDrive，登录同一个 Microsoft 账号，在 OneDrive 里建一个
`BuoySync` 文件夹，然后在两台 Buoy 的设置 →「设备」页选择同一个文件夹。

## 设置步骤

1. Windows 和 macOS 都安装 OneDrive 并登录同一账号。个人免费账号有 5 GB 空间，Buoy 的
   快照很小，一般不需要 Microsoft 365 会员。
2. 在 OneDrive 根目录新建 `BuoySync`（名字随意），等两台电脑都出现这个文件夹。
   OneDrive 的 Files On-Demand 建议把该文件夹设为「始终保留在此设备」，离线时也能读。
3. 两台电脑都打开 Buoy → 设置 →「设备」：
   - 确认「本机名称」（默认是机器名，可以改成「MacBook」「办公室 Windows」）；
   - 点「选择文件夹…」，选择刚才的 `OneDrive/BuoySync` 或它在 Mac 上的
     `~/Library/CloudStorage/.../BuoySync` 等实际本机路径；
   - 等状态显示「已同步 N 台设备」。
4. 打开用量历史，在「来源」旁的下拉框里选择「全部设备」或某一台设备。

两台电脑不必同时在线：本机先写快照，OneDrive 会在之后同步；下次 Buoy 刷新时会重新读取目录。
如果目录不可访问（OneDrive 未运行、占位文件未下载、目录被移动），历史窗口仍显示本机数据并在
底部提示同步失败。

## 只同步什么

共享文件夹结构：

```text
BuoySync/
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
  "rows": [ /* day、source、model、token、请求、测速、费用等每日计数 */ ]
}
```

- **只写每日汇总**：行内容就是本地 `DailyUsageRow`，按日 × 来源 × 模型；不写 prompt、回答、
  工具输入输出、会话正文、本机路径或文件游标。原始日志和 SQLite 索引完全留在各台设备。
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
- **「现在」页实时速度**：仍只读本机会话日志，没有多设备实时速度。
- **「今日用量」和迷你卡片**：仍只统计本机，标题已标明「本机」。托盘提示和系统小组件同样
  只读本机历史，不跟随历史窗口的设备筛选。
- **Codex 配额**：是账号级数据，不会把各台设备的剩余额度相加。本版估算仍使用本机 Codex
  用量，不合并其他设备的账号用量。

跨时区的两台设备目前按各自的本地日 `day` 合并；快照会带 `timezone_offset_minutes`，但界面
还没有按查看者时区重分桶。跨时区合并时同一天的含义可能略有偏差。同步快照里的统计计数也不是
端到端加密的，能看到 OneDrive 文件夹的人可以看到这些计数；需要更高隐私时可后续加口令加密。

## 移除设备

在设置 →「设备」的已发现设备列表里，非本机设备旁有「移除」。它只会从这个共享文件夹删除该设备
的所有快照文件（包括冲突副本），不会碰到那台设备的本机数据。如果那台设备还在并重新同步，它会
再次出现。

## 相关实现

- 核心快照与文件读写：`src/TokenFloatCross.Core/History/UsageSync.cs`
- 应用级同步状态与定时刷新：`src/TokenFloatCross.Desktop/App.axaml.cs`
- 设置页「设备」：`src/TokenFloatCross.Desktop/SettingsWindow.axaml(.cs)`
- 历史窗口设备筛选：`src/TokenFloatCross.Desktop/HistoryWindow.axaml(.cs)`
- 核心测试：`tests/Buoy.Core.Tests/UsageSyncTests.cs`
