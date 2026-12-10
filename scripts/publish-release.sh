#!/usr/bin/env bash
# CI でビルドされた Windows インストーラーを検証し、GitHub Release を公開・確認するスクリプト
set -euo pipefail

cd "$(dirname "$0")/.."

if [[ $# -lt 1 ]]; then
  echo "Usage: bash scripts/publish-release.sh <run-id>" >&2
  exit 1
fi

RUN_ID="$1"
REPO="MochiLog/MochiLog-Windows"
VERSION="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' src/MochiLog.Windows/MochiLog.Windows.csproj | head -n 1)"
TAG="v${VERSION}"
NOTES_FILE="docs/RELEASE_NOTES_${VERSION}.md"
test -n "$VERSION" && test -f "$NOTES_FILE"

TARGET_SHA="$(gh run view "$RUN_ID" -R "$REPO" --json headSha,conclusion --jq 'select(.conclusion=="success") | .headSha')"
if [[ -z "$TARGET_SHA" ]]; then
  echo "ERROR: Run $RUN_ID has not completed with success." >&2
  exit 1
fi

WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/mochilog-win-release.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT

echo "=== 1. Download CI artifacts from run $RUN_ID ==="
gh run download "$RUN_ID" -R "$REPO" -D "$WORK_DIR/artifacts"
SETUP="$(find "$WORK_DIR/artifacts" -name 'MochiLog-Windows-Setup.exe' | head -n 1)"
test -f "$SETUP"

echo "=== 2. Compute SHA-256 and stage release assets ==="
SHA="$(shasum -a 256 "$SETUP" | awk '{print $1}')"
mkdir -p "$WORK_DIR/stage"
cp "$SETUP" "$WORK_DIR/stage/MochiLog-Windows-Setup.exe"
cp "$SETUP" "$WORK_DIR/stage/MochiLog-Windows-Alpha-Setup.exe"
printf '%s  MochiLog-Windows-Setup.exe\n%s  MochiLog-Windows-Alpha-Setup.exe\n' "$SHA" "$SHA" \
  > "$WORK_DIR/stage/MochiLog-Windows.sha256"

echo "=== 3. Publish GitHub Release $TAG ==="
gh release create "$TAG" \
  -R "$REPO" \
  --target "$TARGET_SHA" \
  --title "MochiLog Windows ${VERSION}" \
  --notes-file "$NOTES_FILE" \
  "$WORK_DIR/stage/MochiLog-Windows-Setup.exe" \
  "$WORK_DIR/stage/MochiLog-Windows-Alpha-Setup.exe" \
  "$WORK_DIR/stage/MochiLog-Windows.sha256"

echo "=== 4. Verify published release assets ==="
gh release view "$TAG" -R "$REPO" \
  --json tagName,isDraft,isPrerelease,url,assets \
  --jq '{tagName, isDraft, isPrerelease, url, assets: [.assets[] | {name, size}]}'
echo "=== DONE: MochiLog Windows ${VERSION} published (SHA-256: $SHA) ==="
