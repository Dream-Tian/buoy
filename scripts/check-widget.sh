#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
mkdir -p artifacts/preview artifacts/swift-module-cache
if ! command -v dotnet >/dev/null 2>&1; then PATH="$HOME/.dotnet:$PATH"; fi
dotnet run --project tests/WidgetKit/WidgetChecks.csproj -c Release -- artifacts/preview/widget-example.json
swiftc -parse-as-library -D WIDGET_TESTS -target "$(uname -m)-apple-macosx14.0" \
  -module-cache-path artifacts/swift-module-cache \
  macos-widget/KoiDialWidget.swift tests/WidgetKit/WidgetChecks.swift \
  -o artifacts/preview/check-widget
artifacts/preview/check-widget "$@"
