---
name: koidial-release
description: Use for KoiDial release requests in this repository, including 提交推送并创建标签, publishing, tagging, or checking the Release workflow after changes.
---

# KoiDial release

Use `scripts/release.sh` instead of repeating the release mechanics by hand. It
updates the copy of the version in the project file, macOS widget plist (plus
the build number), Windows installer, README badge and update-manifest release
notes. It runs the Core tests and a desktop Release build by default, commits
all working-tree changes, creates an annotated `v<version>` tag, pushes `main`
and the tag, and prints the GitHub Actions run link.

## Flow

1. Read `git status --short` and `git diff --stat` to see what will be released.
   Pick the bump from the change: user-facing feature → `minor`, fix or small
   tweak → `patch`, breaking change → `major`. Only use `major` when asked.
2. Write a short, user-facing Chinese release note and optionally a concise
   commit subject.
3. Run from the repository root:

   ```sh
   scripts/release.sh <patch|minor|major|X.Y.Z> "<release notes>" --message "<commit title>"
   ```

4. Report the commit, version, annotated tag and workflow link printed by the
   script. The tag is enough to trigger publishing; do not wait for CI unless
   the user asks.
5. If the script fails before pushing, inspect its output and repository state
   before retrying. Do not rerun blindly if the version was already bumped or
   the commit/tag already exists locally. If commit and tag were created but
   push failed, run `git push origin main v<version>` after fixing the cause.
6. Use `--dry-run` to preview without changing files. Use `--skip-checks` only
   when the user explicitly asks to skip verification; use `--no-push` only
   for a local trial. Do not commit, push or tag unless the user asked.

## Local sandbox environment

In this macOS workspace the default dotnet telemetry / NuGet paths under
`$HOME` are not writable, and `dotnet` is not on PATH. Export these before
running the script:

```sh
AVALONIA_TELEMETRY_OPTOUT=1 \
DOTNET_ROOT="$HOME/.dotnet" \
DOTNET_CLI_HOME="$PWD/.dotnet-home" \
NUGET_PACKAGES="$PWD/.nuget/packages" \
NUGET_HTTP_CACHE_PATH="$PWD/.nuget/http-cache" \
scripts/release.sh ...
```

Without `AVALONIA_TELEMETRY_OPTOUT=1`, the desktop Release build fails with
MSB4018 (`AvaloniaStatsTask` cannot write
`~/Library/Application Support/AvaloniaUI/BuildServices/buildtasks.log`). The
script aborts during checks before bumping versions or creating a commit/tag;
verify `git status` is unchanged, then retry with the variable set.
