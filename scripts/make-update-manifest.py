#!/usr/bin/env python3
"""Build the cross-platform update manifest from release artifacts."""

import argparse
import hashlib
import json
from pathlib import Path


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True)
    parser.add_argument("--artifacts", default="artifacts")
    parser.add_argument("--repo", default="Dream-Tian/koidial")
    parser.add_argument("--tag", default="")
    parser.add_argument("--notes", default=None)
    parser.add_argument("--notes-file", default="")
    parser.add_argument("--require-all", action="store_true")
    return parser.parse_args()


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def main() -> int:
    args = parse_args()
    artifacts = Path(args.artifacts).resolve()
    tag = args.tag or f"v{args.version}"
    notes = args.notes
    if notes is None:
        notes = {
            "1.6.0": "Buoy 现已更名为 KoiDial（有余）。1.5.0 用户请退出旧版，从 GitHub Releases 手动安装一次。原设置和历史会自动沿用。",
            "1.7.0": "新增 Codex / DSH 实时会话标题、今日缓存命中率，并支持主窗口自由缩放和界面等比放大。",
            "1.7.1": "修复 macOS 主窗口拖动边缘无法缩放的问题。",
            "1.8.0": "新增 ZCode / OpenCode 实时会话标题、子智能体会话聚合和可配置的「现在」显示列；优化内存占用、日志读取与模型输出排行，用量历史默认打开今天。",
            "1.8.1": "用量历史默认打开 7 天；模型输出占比改用进度条显示。",
            "1.9.0": "修复 macOS 桌面小组件更新后空白或停在旧值的问题；设置「通用 → 网络」可配置本地 HTTP 代理和 ChatGPT 配额接口（支持 chatgpt.com 加速地址）。",
            "1.9.1": "设置窗口和用量历史窗口也支持拖动边缘缩放；设置窗口最小尺寸为 460 × 480。",
            "1.9.2": "「现在」页的今日用量和迷你卡片改为合并全部已同步设备（同步关闭或失败时只统计本机）；迷你卡片标签改为「今日 Token」。",
            "1.9.3": "修复 OpenCode 暂不可读时历史丢失、多设备全选漏计和超大快照覆盖问题。配额查询跟随 CODEX_HOME，可单独关闭。自定义配额接口仅支持 HTTPS，升级后请在「通用 → 网络」重新确认站点。",
            "1.10.0": "加快多设备同步和历史查询，切换日期、来源或设备时复用已加载的数据。主窗和历史窗新增同步状态入口，可查看各设备更新时间、异常文件和上次完整同步时间，并直接重试。",
            "1.10.1": "配额页新增 Z.ai Start Plan 额度：当 ZCode 最近查询过额度时，显示 GLM 模型的一次性 Token 额度、已用百分比、剩余量和到期时间。数据只读自本机 ZCode 日志，不参与多设备同步。",
            "1.11.0": "新增菜单栏用量快捷面板和轻量模式；修复轻量模式下系统小组件不随用量更新、与面板数据不一致的问题。",
            "1.11.1": "托盘用量面板和系统小组件改为合计所有已同步设备；同步关闭或读取失败时仍只显示本机，模型筛选同样作用于多设备合计。",
            "1.11.2": "为 Codex 自动审查代理 codex-auto-review 补充短上下文（输入 ≤272K）与长上下文（输入 >272K）两档价格；已有未定价日汇总需在对应设备清空并回填后才会按新价格重算。",
            "1.11.3": "内置价目表新增 Kimi K3.2 Flash（kimi-k3.2-flash，别名 k3.2-flash）：输入 $0.30、输出 $1.20、缓存命中 $0.006，5 分钟 / 1 小时缓存写入 $0.30 / $0.60（美元 / 百万 token）；已有未定价日汇总需在对应设备清空并回填后才会重算。同时升级到 .NET 10 与 Avalonia 11.3.24。",
            "1.12.0": "刷新按钮及用量历史的刷新、CSV 导出现在会显示执行中、成功或失败状态；修复 Windows 无边框窗口无法拖动边缘和角落缩放的问题，并统一了按钮的按下与禁用反馈。",
            "1.13.0": "重做紧凑版用量历史：默认最小宽度，新增可排序的供应商/模型汇总表；主界面移除来源/会话明细并缩小窗口，仅保留总体实时速度。同步清理底部说明、空指标列和多余设备台数，只保留同步状态显示设备数量。",
            "1.13.1": "用量历史新增「最快速度」列：与主界面同口径的 3 秒实测峰值，可点击排序；多设备同步各自的实测峰值并取最高值。历史页头部更简洁，仅保留日期范围。",
        }.get(args.version, f"KoiDial {args.version}")
    if args.notes_file:
        notes = Path(args.notes_file).read_text(encoding="utf-8").strip()

    filenames = {
        "macos-arm64": f"KoiDial-{args.version}-macos-arm64.zip",
        "windows-x64": f"KoiDial-Setup-{args.version}.exe",
    }
    platforms: dict[str, dict[str, object]] = {}
    for platform_key, filename in filenames.items():
        path = artifacts / filename
        if not path.is_file():
            continue
        platforms[platform_key] = {
            "url": f"https://github.com/{args.repo}/releases/download/{tag}/{filename}",
            "sha256": sha256(path),
            "size": path.stat().st_size,
        }

    missing = [key for key in filenames if key not in platforms]
    if args.require_all and missing:
        raise SystemExit("Missing release packages: " + ", ".join(missing))
    if not platforms:
        raise SystemExit("No release packages found")

    manifest = {"version": args.version, "notes": notes, "platforms": platforms}
    output = artifacts / "update-manifest.json"
    output.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {output} ({', '.join(platforms)})")
    if missing:
        print("Missing platforms: " + ", ".join(missing))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
