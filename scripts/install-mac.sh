#!/bin/sh
# 把 artifacts/KoiDial.app 安装到 /Applications。
# 关键点：替换 bundle 后小组件扩展经常从 pluginkit 注册表里掉出去（小组件库整个变空），
# 必须手动 pluginkit -a 注册回去，再重启 Dock 让小组件库重新枚举。
set -eu
root="$(CDPATH= cd -- "$(dirname "$0")/.." && pwd)"
app="$root/artifacts/KoiDial.app"
target="/Applications/KoiDial.app"
legacy="/Applications/Buoy.app"

if [ ! -d "$app" ]; then
  echo "artifacts/KoiDial.app 不存在，先运行 scripts/package-mac.sh"
  exit 1
fi

# 只替换同一 bundle id 的应用。旧版原地升级后，外层仍可能叫 Buoy.app。
previous="$target"
if [ ! -e "$target" ] && [ -d "$legacy" ]; then previous="$legacy"; fi
if [ -e "$previous" ] || [ -L "$previous" ]; then
  bundle_id="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$previous/Contents/Info.plist")"
  if [ "$bundle_id" != "app.buoy.desktop" ] || [ -L "$previous" ]; then
    echo "无法确认 $previous 是本项目的安装副本，保留原文件。"
    exit 1
  fi
fi

stage="$(mktemp -d /Applications/.KoiDial-install.XXXXXXXX)"
trap 'if [ ! -e "$stage/previous.app" ]; then rm -rf "$stage"; fi' EXIT
ditto "$app" "$stage/KoiDial.app"
codesign --verify --strict "$stage/KoiDial.app"
if [ -d "$previous" ]; then
  osascript -e 'if application id "app.buoy.desktop" is running then tell application id "app.buoy.desktop" to quit' >/dev/null 2>&1 || true
  sleep 1
  if pgrep -f "^$previous/Contents/MacOS/(Buoy|KoiDial)( |$)" >/dev/null; then
    echo "请先从菜单栏退出正在运行的应用。"
    exit 1
  fi
  mv "$previous" "$stage/previous.app"
fi
if ! mv "$stage/KoiDial.app" "$target"; then
  if [ -e "$stage/previous.app" ]; then mv "$stage/previous.app" "$previous"; fi
  exit 1
fi
# 旧的小组件进程还映射着被替换的扩展文件，结束它，chronod 才会拉起新扩展。
/usr/bin/pkill -f 'KoiDialWidget.appex/Contents/MacOS/KoiDialWidget' 2>/dev/null || true
# 替换 bundle 后 LaunchServices 可能还挂着旧记录（我们见过 launch-disabled），
# 强制重新登记一次，再让 pluginkit 记录新的扩展路径。
"/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister" -f "$target" 2>/dev/null || true
pluginkit -a "$target/Contents/PlugIns/KoiDialWidget.appex" 2>/dev/null || true
if ! open "$target"; then
  if [ -d "$stage/previous.app" ]; then
    mv "$target" "$stage/KoiDial.app"
    mv "$stage/previous.app" "$previous"
  fi
  exit 1
fi
rm -rf "$stage/previous.app"
sleep 2
killall chronod 2>/dev/null || true
killall Dock 2>/dev/null || true
echo "已安装到 ${target}，小组件扩展已重新注册。"
