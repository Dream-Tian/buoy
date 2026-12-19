# 应用内更新

Buoy 的更新清单发布在 GitHub Releases 的 `update-manifest.json`。默认地址是
`https://github.com/Dream-Tian/buoy/releases/latest/download/update-manifest.json`，在设置 →「关于」里可以修改。

## 清单格式

清单按平台列出当前版本的安装包。应用只读取当前平台项，其他平台的内容会被忽略。

```json
{
  "version": "1.5.0",
  "notes": "自动更新与 Windows 安装器。",
  "platforms": {
    "macos-arm64": {
      "url": "https://github.com/Dream-Tian/buoy/releases/download/v1.5.0/Buoy-1.5.0-macos-arm64.zip",
      "sha256": "<64 位十六进制>",
      "size": 12345678
    },
    "windows-x64": {
      "url": "https://github.com/Dream-Tian/buoy/releases/download/v1.5.0/Buoy-Setup-1.5.0.exe",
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
     安装完成后再启动新版。安装器按用户安装到 `%LOCALAPPDATA%\Programs\Buoy`，不需要管理员权限。
   - macOS：用 `ditto` 解压 zip，验证包内 `.app` 的 bundle id 和版本号，然后由一个等待当前进程退出的
     小脚本把旧 `.app` 移到备份位置、换上新 `.app` 并重新打开；失败会恢复旧版本。
5. 退出应用并重启。设置、历史、日志索引和同步配置都在用户数据目录，不随应用替换丢失。

## 构建与发布

- `scripts/package-mac.sh`：产出 `Buoy.app`、`Buoy.dmg` 和 `Buoy-<version>-macos-arm64.zip`。
- `scripts/package-windows.ps1`：发布 win-x64 自包含程序并编译 `installer/Buoy.iss`，产出
  `Buoy-Setup-<version>.exe`。需要 Inno Setup 6。
- `scripts/make-update-manifest.py`：扫描 `artifacts/` 下的两个平台产物，生成清单；发布时使用
  `--require-all` 确保两个平台都有。
- 推送 `v<version>` 标签会触发 `.github/workflows/release.yml`：分别构建 macOS 和 Windows 产物，
  汇总生成清单，创建 GitHub Release 并上传 DMG、zip、安装器和 manifest。

## 安全边界

当前 macOS 构建仍使用 Apple Development 签名、没有公证；Windows 安装器没有代码签名。因此：

- 其他用户首次打开仍可能看到 Gatekeeper / SmartScreen 警告；
- 应用内更新完整性依赖 GitHub 的 HTTPS 和清单里的 SHA-256，下载包没有额外的代码签名身份校验。

清单地址可在设置里改成任意 HTTPS 地址，因此不要把来源不明的清单地址用于正式分发。后续补上 Developer ID
公证和 Windows 签名时，更新包与清单的结构不需要改变。
