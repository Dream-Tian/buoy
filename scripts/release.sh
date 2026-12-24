#!/usr/bin/env bash
# Bump version metadata, verify, commit, tag, push, and locate the Actions run.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: scripts/release.sh <patch|minor|major|X.Y.Z> "<release notes>" [options]

Updates the app, widget, installer, and README versions, adds the release note
to scripts/make-update-manifest.py, runs the Core tests and a Release build,
commits all working-tree changes, creates an annotated v<version> tag, pushes
main and the tag to origin, and prints the GitHub Actions run link.

Options:
  -m, --message <text>   Commit subject (default: Release KoiDial <version>)
      --skip-checks      Skip Core tests and the Release build (not recommended)
      --dry-run          Print the planned version and steps; change nothing
      --no-push          Commit and tag locally without pushing or checking Actions
  -h, --help             Show this help
EOF
}

fail() {
  printf 'release.sh: %s\n' "$*" >&2
  exit 1
}

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

target=""
notes=""
commit_message=""
skip_checks=0
dry_run=0
push=1

while [ $# -gt 0 ]; do
  case "$1" in
    -h|--help)
      usage
      exit 0
      ;;
    --dry-run)
      dry_run=1
      shift
      ;;
    --skip-checks)
      skip_checks=1
      shift
      ;;
    --no-push)
      push=0
      shift
      ;;
    -m|--message)
      [ $# -ge 2 ] || fail "--message needs a value"
      commit_message="$2"
      shift 2
      ;;
    --)
      shift
      while [ $# -gt 0 ]; do
        if [ -z "$target" ]; then target="$1"
        elif [ -z "$notes" ]; then notes="$1"
        else fail "too many arguments: $1"
        fi
        shift
      done
      ;;
    -*)
      fail "unknown option: $1 (try --help)"
      ;;
    *)
      if [ -z "$target" ]; then target="$1"
      elif [ -z "$notes" ]; then notes="$1"
      else fail "too many arguments: $1"
      fi
      shift
      ;;
  esac
done

if [ -z "$target" ] || [ -z "$notes" ]; then
  usage >&2
  exit 2
fi

csproj="src/KoiDial.Desktop/KoiDial.Desktop.csproj"
[ -f "$csproj" ] || fail "run this from the KoiDial repository"
current="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$csproj" | head -1)"
[[ "$current" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "cannot parse current version: $current"
IFS=. read -r current_major current_minor current_patch <<< "$current"

case "$target" in
  patch)
    version="$current_major.$current_minor.$((10#$current_patch + 1))"
    ;;
  minor)
    version="$current_major.$((10#$current_minor + 1)).0"
    ;;
  major)
    version="$((10#$current_major + 1)).0.0"
    ;;
  *)
    [[ "$target" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
      || fail "version must be patch, minor, major, or X.Y.Z (got: $target)"
    version="$target"
    ;;
esac

[ "$version" != "$current" ] || fail "new version $version must differ from current version $current"
tag="v$version"
branch="$(git branch --show-current)"
[ "$branch" = "main" ] || fail "run this on main (current: ${branch:-detached HEAD})"
if git rev-parse -q --verify "refs/tags/$tag" >/dev/null; then
  fail "tag $tag already exists locally"
fi
if [ "$push" = 1 ]; then
  remote_tag="$(git ls-remote --tags origin "refs/tags/$tag" 2>/dev/null || true)"
  [ -z "$remote_tag" ] || fail "tag $tag already exists on origin"
fi

if [ -z "$commit_message" ]; then
  commit_message="Release KoiDial $version"
fi

if [ "$dry_run" = 1 ]; then
  printf 'Dry run: KoiDial %s -> %s (tag %s)\n' "$current" "$version" "$tag"
  printf '  commit: %s\n' "$commit_message"
  printf '  notes:  %s\n' "$notes"
  if [ "$skip_checks" = 0 ]; then
    echo "  checks: Core tests + desktop Release build"
  else
    echo "  checks: skipped"
  fi
  echo "No files changed."
  exit 0
fi

if [ "$skip_checks" = 0 ]; then
  dotnet_bin="${DOTNET:-}"
  if [ -z "$dotnet_bin" ]; then
    if command -v dotnet >/dev/null 2>&1; then
      dotnet_bin="$(command -v dotnet)"
    elif [ -x "$HOME/.dotnet/dotnet" ]; then
      dotnet_bin="$HOME/.dotnet/dotnet"
    else
      fail "dotnet not found; install .NET 10 or set DOTNET=/path/to/dotnet"
    fi
  fi
  echo "==> Core tests"
  "$dotnet_bin" test tests/KoiDial.Core.Tests/KoiDial.Core.Tests.csproj \
    -c Release --nologo --verbosity minimal
  echo "==> Desktop Release build"
  "$dotnet_bin" build "$csproj" -c Release --nologo --verbosity minimal
fi

python3 - "$version" "$notes" <<'PY'
import json
import re
import sys
from pathlib import Path

version, notes = sys.argv[1:3]


def rewrite(path, pattern, replacement):
    path = Path(path)
    old = path.read_text(encoding="utf-8")
    new, count = re.subn(pattern, replacement, old, count=1, flags=re.M)
    if count != 1:
        raise SystemExit(f"release.sh: expected exactly one match in {path}")
    path.write_text(new, encoding="utf-8")


rewrite(
    "src/KoiDial.Desktop/KoiDial.Desktop.csproj",
    r"<Version>[^<]+</Version>",
    f"<Version>{version}</Version>",
)
rewrite(
    "installer/KoiDial.iss",
    r'(#define\s+AppVersion\s+")[^"]+(")',
    lambda match: match.group(1) + version + match.group(2),
)
rewrite(
    "README.md",
    r"(badge/version-)[0-9]+\.[0-9]+\.[0-9]+(-informational\.svg)",
    lambda match: match.group(1) + version + match.group(2),
)

plist_path = Path("macos-widget/Widget-Info.plist")
plist = plist_path.read_text(encoding="utf-8")
plist, count = re.subn(
    r"(<key>CFBundleShortVersionString</key>\s*<string>)[^<]+(</string>)",
    lambda match: match.group(1) + version + match.group(2),
    plist,
    count=1,
)
if count != 1:
    raise SystemExit("release.sh: expected CFBundleShortVersionString in Widget-Info.plist")
build = re.search(r"(<key>CFBundleVersion</key>\s*<string>)(\d+)(</string>)", plist)
if not build:
    raise SystemExit("release.sh: expected numeric CFBundleVersion in Widget-Info.plist")
plist = plist[:build.start()] + build.group(1) + str(int(build.group(2)) + 1) + build.group(3) + plist[build.end():]
plist_path.write_text(plist, encoding="utf-8")

manifest_path = Path("scripts/make-update-manifest.py")
manifest = manifest_path.read_text(encoding="utf-8")
marker = '        }.get(args.version, f"KoiDial {args.version}")'
if manifest.count(marker) != 1:
    raise SystemExit("release.sh: cannot find the release-notes map in make-update-manifest.py")
if re.search(rf'^\s+["\']{re.escape(version)}["\']\s*:', manifest, re.M):
    raise SystemExit(f"release.sh: release notes for {version} already exist")
entry = "            " + json.dumps(version) + ": " + json.dumps(notes, ensure_ascii=False) + ",\n"
manifest = manifest.replace(marker, entry + marker, 1)
compile(manifest, str(manifest_path), "exec")
manifest_path.write_text(manifest, encoding="utf-8")
PY

git diff --check
git add -A
git diff --cached --check
git commit -m "$commit_message" -m "$notes"
git tag -a "$tag" -m "KoiDial（有余）$version"

if [ "$push" = 1 ]; then
  if ! git push origin main "$tag"; then
    printf '\nCommit and tag exist locally. After fixing the push issue, run: git push origin main %s\n' "$tag" >&2
    exit 1
  fi

  run_url=""
  origin_url="$(git remote get-url origin 2>/dev/null || true)"
  if command -v gh >/dev/null 2>&1 && [[ "$origin_url" == *github.com* ]]; then
    for _ in 1 2 3 4 5; do
      run_url="$(gh run list --workflow Release --limit 15 --json headBranch,url \
        --jq '.[] | select(.headBranch == "'"$tag"'") | .url' 2>/dev/null | head -1 || true)"
      [ -n "$run_url" ] && break
      sleep 1
    done
  fi
else
  run_url=""
fi

echo
echo "Released KoiDial $version"
echo "  commit: $(git rev-parse --short HEAD)"
if [ "$push" = 1 ]; then
  echo "  tag:    $tag (pushed to origin)"
  if [ -n "$run_url" ]; then
    echo "  Actions: $run_url"
  else
    echo "  Actions: tag pushed; workflow may still be starting."
    echo "           Check: gh run list --workflow Release --limit 5"
  fi
else
  echo "  tag:    $tag (local only; push with: git push origin main $tag)"
fi
if [ -n "$(git status --porcelain)" ]; then
  echo "  Warning: working tree is not clean"
fi
