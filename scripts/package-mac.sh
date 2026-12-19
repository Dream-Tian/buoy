#!/bin/sh
set -eu
if ! command -v dotnet >/dev/null 2>&1; then PATH="$HOME/.dotnet:$PATH"; fi
root="$(CDPATH= cd -- "$(dirname "$0")/.." && pwd)"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/KoiDial.Desktop/KoiDial.Desktop.csproj" | head -1)"
widget_info="$root/macos-widget/Widget-Info.plist"
widget_version="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$widget_info" 2>/dev/null || true)"
build_number="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$widget_info" 2>/dev/null || true)"
if [ -z "$version" ] || [ -z "$build_number" ]; then
  echo "无法从 csproj / Widget-Info.plist 读取版本号" >&2
  exit 1
fi
if [ "$version" != "$widget_version" ]; then
  echo "版本号不一致：csproj=$version，Widget-Info.plist=$widget_version" >&2
  exit 1
fi
publish="$root/artifacts/koidial-osx-arm64"
app="$root/artifacts/KoiDial.app"
dmg="$root/artifacts/KoiDial.dmg"
widget="$root/macos-widget"
swift_cache="$root/artifacts/swift-module-cache"

car_out="$root/artifacts/assetcatalog"
assets_car=""
app_icon=""
icon_source=""
if command -v xcrun >/dev/null 2>&1; then
  if [ -d "$root/assets/AppIcon.icon" ]; then
    icon_source="$root/assets/AppIcon.icon"
  elif [ -d "$root/assets/Assets.xcassets" ]; then
    icon_source="$root/assets/Assets.xcassets"
  fi
fi
if [ -n "$icon_source" ]; then
  rm -rf "$car_out"; mkdir -p "$car_out"
  if xcrun actool "$icon_source" --compile "$car_out" --platform macosx --minimum-deployment-target 12.0 --app-icon AppIcon --output-partial-info-plist "$car_out/partial.plist" >/dev/null 2>&1; then
    assets_car="$car_out/Assets.car"
    app_icon="$car_out/AppIcon.icns"
    echo "已生成图标资源 Assets.car"
  else
    echo "警告：actool 失败，回退到 KoiDial.icns"
  fi
fi
if [ -z "$app_icon" ]; then
  app_icon="$root/assets/KoiDial.icns"
fi

# 防止增量发布把旧版本的程序集打入新安装包。
rm -rf "$publish"
dotnet publish "$root/src/KoiDial.Desktop/KoiDial.Desktop.csproj" \
  -c Release -r osx-arm64 --self-contained true -o "$publish"

rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/PlugIns" "$app/Contents/Resources"
cp -R "$publish"/. "$app/Contents/MacOS/"
# 不要在这里写 LSUIElement：应用一旦标成 UIElement，ExtensionKit 会把它的
# WidgetKit 扩展当成 “restricted or unknown” 直接忽略，小组件库和桌面小部件
# 都会消失。Dock 隐藏交给 Program.cs 里的 MacOSPlatformOptions.ShowInDock = false。
cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>KoiDial</string>
  <key>CFBundleDisplayName</key><string>KoiDial</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleIconName</key><string>AppIcon</string>
  <key>CFBundleExecutable</key><string>KoiDial</string>
  <key>CFBundleIdentifier</key><string>app.buoy.desktop</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$build_number</string>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleSupportedPlatforms</key><array><string>MacOSX</string></array>
  <key>NSHighResolutionCapable</key><true/>
  <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key><string>KoiDial</string>
      <key>CFBundleURLSchemes</key><array><string>koidial</string><string>buoy</string></array>
    </dict>
  </array>
</dict>
</plist>
EOF
chmod +x "$app/Contents/MacOS/KoiDial"
# Buoy 1.5.0 的更新器查找旧路径并校验原 bundle id。保留相对链接，不打包第二个程序。
ln -s KoiDial "$app/Contents/MacOS/Buoy"
cp "$app_icon" "$app/Contents/Resources/AppIcon.icns"
if [ -n "$assets_car" ]; then cp "$assets_car" "$app/Contents/Resources/Assets.car"; fi

KOIDIAL_WIDGET_PROVISIONING_PROFILE="${KOIDIAL_WIDGET_PROVISIONING_PROFILE:-${BUOY_WIDGET_PROVISIONING_PROFILE:-}}"
KOIDIAL_APP_PROVISIONING_PROFILE="${KOIDIAL_APP_PROVISIONING_PROFILE:-${BUOY_APP_PROVISIONING_PROFILE:-}}"
if command -v swiftc >/dev/null 2>&1; then
  widget_app="$app/Contents/PlugIns/KoiDialWidget.appex"
  mkdir -p "$widget_app/Contents/MacOS" "$swift_cache"
  swiftc \
    -parse-as-library \
    -application-extension \
    -target arm64-apple-macosx14.0 \
    -module-name KoiDialWidget \
    -module-cache-path "$swift_cache" \
    -O \
    -Xlinker -e -Xlinker _NSExtensionMain \
    -o "$widget_app/Contents/MacOS/KoiDialWidget" \
    "$widget/KoiDialWidget.swift" \
    -framework WidgetKit \
    -framework SwiftUI \
    -framework Foundation
  sed 's/$(PRODUCT_MODULE_NAME)/KoiDialWidget/g' "$widget/Widget-Info.plist" > "$widget_app/Contents/Info.plist"
  mkdir -p "$widget_app/Contents/Resources"
  cp "$app_icon" "$widget_app/Contents/Resources/AppIcon.icns"
  if [ -n "$assets_car" ]; then cp "$assets_car" "$widget_app/Contents/Resources/Assets.car"; fi
  if [ -n "${KOIDIAL_WIDGET_PROVISIONING_PROFILE:-}" ]; then
    cp "$KOIDIAL_WIDGET_PROVISIONING_PROFILE" "$widget_app/Contents/embedded.provisionprofile"
  fi

  swiftc \
    -emit-library \
    -target arm64-apple-macosx14.0 \
    -module-name KoiDialWidgetBridge \
    -module-cache-path "$swift_cache" \
    -O \
    -o "$app/Contents/MacOS/libKoiDialWidgetBridge.dylib" \
    "$widget/KoiDialWidgetBridge.swift" \
    -framework WidgetKit \
    -framework Foundation
  if [ -n "${KOIDIAL_APP_PROVISIONING_PROFILE:-}" ]; then
    cp "$KOIDIAL_APP_PROVISIONING_PROFILE" "$app/Contents/embedded.provisionprofile"
  fi
else
  echo "警告：未找到 swiftc，跳过 WidgetKit 扩展。"
fi

if command -v codesign >/dev/null 2>&1; then
  identity="${CODESIGN_IDENTITY:-}"
  if [ -z "$identity" ]; then
    identity="$(security find-identity -v -p codesigning 2>/dev/null | sed -n 's/.*"\(Apple Development:.*\)"/\1/p' | head -1)"
  fi
  if [ -z "$identity" ]; then
    echo "警告：没找到 Apple Development 证书，退回 ad-hoc 签名（WidgetKit 扩展不会工作）。"
    identity="-"
  fi
  echo "使用签名身份：$identity"
  if [ -d "$app/Contents/PlugIns/KoiDialWidget.appex" ]; then
    codesign --force --deep --sign "$identity" "$app"
    codesign --force --sign "$identity" --entitlements "$widget/KoiDialWidget.entitlements" "$app/Contents/PlugIns/KoiDialWidget.appex"
    codesign --force --sign "$identity" --entitlements "$widget/App.entitlements" "$app"
  else
    codesign --force --deep --sign "$identity" --entitlements "$widget/App.entitlements" "$app"
  fi
fi
rm -f "$dmg"
if ! hdiutil create -volname KoiDial -srcfolder "$app" -ov -format UDZO "$dmg"; then
  echo "警告：hdiutil 生成 DMG 失败，KoiDial.app 仍然可用。"
fi
update_zip="$root/artifacts/KoiDial-$version-macos-arm64.zip"
rm -f "$update_zip"
ditto -c -k --sequesterRsrc --keepParent "$app" "$update_zip"
echo "已生成 $update_zip"
python3 "$root/scripts/make-update-manifest.py" --version "$version" --artifacts "$root/artifacts"
echo "已生成 $app"
