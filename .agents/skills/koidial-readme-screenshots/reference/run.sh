#!/bin/sh
set -eu
cd "$(dirname "$0")"
ROOT="$(cd ../.. && pwd)"
unset DSH_HOME
export HOME="$PWD/home"
export CFFIXED_USER_HOME="$HOME"
export XDG_DATA_HOME="$HOME/.local/share"
export TMPDIR="$HOME/tmp/"
mkdir -p "$TMPDIR" "$XDG_DATA_HOME" "$HOME/Library/Application Support"
export DOTNET_ROOT="/Users/tian/.dotnet"
export DOTNET_CLI_HOME="$ROOT/.dotnet-home"
export NUGET_PACKAGES="$ROOT/.dotnet-home/.nuget/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export AVALONIA_TELEMETRY_OPTOUT=1
"/Users/tian/.dotnet/dotnet" bin/Release/net10.0/ScreenshotHarness.dll "$PWD/out" "$PWD/demo-usage.json"
