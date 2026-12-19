# KoiDial（有余）应用内更新

KoiDial 的更新清单发布在 GitHub Releases 的 `update-manifest.json`。默认地址是
`https://github.com/Dream-Tian/koidial/releases/latest/download/update-manifest.json`，在设置 →「关于」里可以修改。

## 从 Buoy 1.5.0 升级

**请先退出 1.5.0，按 [README 的安装步骤](../README.md#安装) 手动安装新版。** 旧版能发现新版本并下载文件，但在用 `FileShare.None` 独占写入下载包时，又通过另一个句柄回读同一文件。校验前就可能报“文件被另一个进程使用”。重复下载不能解决这个问题。

KoiDial 1.6.0 开始在同一读写流上完成写入、刷新、回到文件开头和 SHA-256 校验。校验失败时清理临时包并保留当前程序。这个修复要在运行新版客户端后才会生效。

- **分发**　更新清单现由 `Dream-Tian/koidial` 发布。读取旧设置时，KoiDial 将原先 `Dream-Tian/buoy` 的默认更新地址切换到新仓库，保留自定义清单地址。Release 工作流用 `GITHUB_REPOSITORY` 生成下载链接。
- **macOS**　应用及扩展继续使用 `app.buoy.desktop`、`app.buoy.desktop.widget`，保留两种现有 WidgetKit 的 kind 和 `buoy://` 链接。新链接使用 `koidial://`。包内的 `Contents/MacOS/Buoy` 是指向 `KoiDial` 的相对链接，供旧安装器检查。旧安装器保留外层应用文件名，可能显示为 `Buoy.app`。
- **Windows**　保留安装器 AppId，并通过 [UsePreviousAppDir](https://jrsoftware.org/inno-setup/documentation/topic_setup_usepreviousappdir.htm) 沿用先前的安装目录。清理已识别旧安装的程序文件与快捷方式。首次启动会迁移原有的登录启动项。
- **数据**　新装使用 `KoiDial`。升级沿用已有的 `Buoy` 目录，主程序与小组件按相同顺序选取。目录之间不会复制或合并数据库，设备 ID 与同步路径保持不变。

## 清单格式

清单按平台列出当前版本的安装包。应用只读取当前平台项，其他平台的内容会被忽略。

```json
{
  "version": "1.6.0",
  "notes": "Buoy 现已更名为 KoiDial（有余），1.5.0 用户请手动升级。",
  "platforms": {
    "macos-arm64": {
      "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-1.6.0-macos-arm64.zip",
      "sha256": "<64 位十六进制>",
      "size": 12345678
    },
    "windows-x64": {
      "url": "https://github.com/Dream-Tian/koidial/releases/download/v1.6.0/KoiDial-Setup-1.6.0.exe",
      "sha256": "<64 位十六进制>",
      "size": 23456789
    }
  }
}
```

平台键由系统与 CPU 架构决定：`macos-arm64`、`macos-x64`、`windows-x64`、`windows-arm64`。当前发布脚本只产出
`macos-arm64` 和 `windows-x64`。`size` 缺失时跳过大小检查，但仍必须校验 `sha256`。

## 更新流程

1. 启动后（如果启用「自动检查更新」，且离上次检查超过 24 小时）或点击「检查更新」时读取清单。
2. 清单版本高于当前程序版本（`Assembly.Version`）时，在设置 →「关于」显示更新说明和「下载并安装」按钮。
   自动检查只打开这个页面，不会静默安装。
3. 用户点击后下载当前平台的包到系统临时目录，并核对清单里的字节数和 SHA-256。
4. 校验通过后：
   - Windows：启动 Inno Setup 安装器（`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS`），
     安装完成后再启动新版。新安装默认使用 `%LOCALAPPDATA%\Programs\KoiDial`，不需要管理员权限。
   - macOS：用 `ditto` 解压 zip，验证包内 `.app` 的 bundle id 和版本号，然后由一个等待当前进程退出的
     小脚本把旧 `.app` 移到备份位置、换上新 `.app` 并重新打开。若移动新包失败，脚本会还原备份。
5. 退出应用并重启。设置、历史、日志索引和同步配置都在用户数据目录，不随应用替换丢失。

## 构建与发布

- `scripts/package-mac.sh`：产出 `KoiDial.app`、`KoiDial.dmg` 和 `KoiDial-<version>-macos-arm64.zip`。
- `scripts/package-windows.ps1`：发布 win-x64 自包含程序并编译 `installer/KoiDial.iss`，产出
  `KoiDial-Setup-<version>.exe`。需要 Inno Setup 6。
- `scripts/make-update-manifest.py`：扫描 `artifacts/` 下的两个平台产物，生成清单；发布时使用
  `--require-all` 确保两个平台都有。
- 推送 `v<version>` 标签会触发 `.github/workflows/release.yml`：分别构建 macOS 和 Windows 产物，
  汇总生成清单，创建 GitHub Release 并上传 DMG、zip、安装器和 manifest。

## 安全边界

macOS 本地构建优先使用 Apple Development 签名，没有对应证书时回退到 ad-hoc 签名。当前没有公证，Windows 安装器没有代码签名。

- 其他用户首次打开仍可能看到 Gatekeeper / SmartScreen 警告；
- 应用内更新完整性依赖 GitHub 的 HTTPS 和清单里的 SHA-256，下载包没有额外的代码签名身份校验。

客户端支持 HTTP 和 HTTPS 清单。本地回归测试使用回环地址，正式分发应使用可信的 HTTPS 地址。后续补上 Developer ID
公证和 Windows 签名时，更新包与清单的结构不需要改变。
