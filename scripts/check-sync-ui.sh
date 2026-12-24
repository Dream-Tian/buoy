#!/bin/sh
# 在独立的 macOS / Linux 用户目录中运行实际的 Avalonia 控件，不启动应用生命周期或外部服务。
set -eu
cd "$(dirname "$0")/.."
if ! command -v dotnet >/dev/null 2>&1; then PATH="$HOME/.dotnet:$PATH"; fi
dotnet build tests/SyncDesktop/SyncDesktop.csproj -c Release --nologo
python3 - "$@" <<'PY'
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile

dll = Path("tests/SyncDesktop/bin/Release/net10.0/SyncDesktop.dll").resolve()
dotnet = Path(shutil.which("dotnet")).resolve()
with tempfile.TemporaryDirectory(prefix="koidial-sync-ui-") as temp:
    home = Path(temp).resolve()
    data = home / ".local/share"
    for path in (home, data, home / "Library/Application Support"):
        path.mkdir(exist_ok=True, parents=True)
        (path / ".koidial-test-home").write_text(str(home))
    env = dict(PATH=os.environ["PATH"], HOME=str(home), CFFIXED_USER_HOME=str(home),
               XDG_DATA_HOME=str(data), CODEX_HOME=str(home / ".codex"), TMPDIR=str(home) + "/",
               DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_HOME=str(home), DOTNET_CLI_TELEMETRY_OPTOUT="1")
    subprocess.run([dotnet, dll], cwd=home, env=env, check=True)
    if len(sys.argv) == 2:
        destination = Path(sys.argv[1])
        destination.mkdir(parents=True, exist_ok=True)
        for preview in home.glob("*.png"):
            shutil.copy2(preview, destination / preview.name)
PY
