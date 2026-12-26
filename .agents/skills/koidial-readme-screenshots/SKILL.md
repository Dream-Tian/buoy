---
name: koidial-readme-screenshots
description: Use when KoiDial's UI has changed and the README (or its screenshots) need refreshing. Generates screenshot images from the real Avalonia windows with synthetic demo data, without reading the user's real session logs.
---

# KoiDial README screenshots

Refresh `README.md` descriptions and the screenshots it embeds after a UI change.
The reference harness renders the actual `MainWindow` / `HistoryWindow` /
`SettingsWindow` with Avalonia headless and 2× scaling. All numbers are
invented; no real log data is shown.

## Files

- `reference/Program.cs`, `ScreenshotHarness.csproj`, `gen_demo.py`, `run.sh`
  — copy them into `<repo>/artifacts/screenshot-harness/` (artifacts/ is
  gitignored) and run from the repository root.
- Output: `artifacts/screenshot-harness/out/*.png`
  (`main`, `quota`, `history`, `history-model`, `settings-sources`,
  `settings-devices`).
- Publish into `docs/screenshots/`:
  `now-page.webp` ← main, `usage-history.webp` ← history,
  `usage-history-model.webp` ← history-model, `quota-windows.webp` ← quota,
  `settings-sources.webp`, `settings-devices.webp` (convert with PIL
  `Image.open(...).convert("RGB").save(..., "WEBP", quality=92)`).

## Commands

```sh
mkdir -p artifacts/screenshot-harness
cp .agents/skills/koidial-readme-screenshots/reference/* artifacts/screenshot-harness/
cd artifacts/screenshot-harness
python3 gen_demo.py demo-usage.json    # dates are anchored to date.today()
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_ROOT="$HOME/.dotnet" \
  DOTNET_CLI_HOME="$PWD/../../.dotnet-home" \
  NUGET_PACKAGES="$PWD/../../.dotnet-home/.nuget/packages" \
  DOTNET_CLI_TELEMETRY_OPTOUT=1
"$HOME/.dotnet/dotnet" restore ScreenshotHarness.csproj --nologo
"$HOME/.dotnet/dotnet" build ScreenshotHarness.csproj -c Release --no-restore --nologo
rm -rf home out && ./run.sh
```

`run.sh` starts the harness with an isolated `HOME` / `XDG_DATA_HOME` and sets
`CFFIXED_USER_HOME`. It also `unset DSH_HOME`: the shell environment has
`DSH_HOME=~/.dsh`, and without the unset the History window scans the user's
real DSH SQLite database and adds real totals to the screenshot.
`dotnet` is not on PATH: use `$HOME/.dotnet/dotnet` and set `DOTNET_ROOT`.

## Gotchas

- `MainWindow` constructor starts `_liveTimer` and `ShowPage("Now")` fires
  `RefreshLiveAsync` without awaiting. In the harness, wait for `_liveBusy` to
  be false, stop `_liveTimer`, then set `_liveFrame` (reflection) and call
  `RenderNow`. Also clear `_liveRead` to null or the detail line shows
  "未找到已开启来源的会话目录".
- `HistoryWindow.LoadAsync` overwrites `_localPeakResponses` from real logs.
  After the load settles, set `_localPeakResponses` to synthetic
  `LiveResponse` values and invoke `UpdateReport` to get the 最快速度 column.
  A 3 s response with `OutputTokens = speed × 3` produces that peak.
- For 2× capture the harness wraps the measured content in a `Border` of
  560×360 (etc.) inside a `Viewbox` in a window of 560×2 and 360×2. Before
  restoring `owner.Content`, clear `viewbox.Child` and `stage.Child`, or
  Avalonia throws "control already has a visual parent".
- After midnight, rerun `gen_demo.py` before rerendering. Otherwise today's
  snapshot rows no longer match `DateTime.Today`, so the 今日用量 numbers show 0.
- Screenshot values currently in the README (example data): 现在 216 tok/s,
  今日输入 1212.88万 / 输出 71.12万 / 请求 1,246; 7 天输出 391.4万、输入
  6642.95万、6829 请求、$93.66。If you change the generator, update the alt
  text and description to match.

## README text to review after a UI change

- 功能 → 实时速度（现在）、用量历史、窗口样式
- 使用 → 主窗口与迷你模式 → 用量历史 → 配额 → 设置
- Screenshot links and alt text; remove superseded screenshot files.
- Linked docs: `docs/usage-history-and-quota-estimate.md` (UI section + limits)
  and `docs/usage-sync.md` (界面口径).
