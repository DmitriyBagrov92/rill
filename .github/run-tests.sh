#!/bin/zsh
# Runs this package's own EditMode tests on the self-hosted Mac: a minimal host project that references the checked-out
# package (file:) and lists it as testable, run in batch mode by the local Unity (the Mac's own licence).
set -e
UNITY=${UNITY_CLI:-$HOME/.unity/bin/unity}
EDITOR_VERSION=${UNITY_EDITOR_VERSION:-6000.3.29f1}
PKG=dev.rill.water
SRC=${GITHUB_WORKSPACE:-$(cd "$(dirname "$0")/.." && pwd)}
HOST=${UNITY_CI_HOST:-$HOME/unity-ci/rill-host}
mkdir -p "$HOST/Packages" "$HOST/ProjectSettings" "$HOST/Assets"
printf 'm_EditorVersion: %s\n' "$EDITOR_VERSION" > "$HOST/ProjectSettings/ProjectVersion.txt"
cat > "$HOST/Packages/manifest.json" <<JSON
{
  "dependencies": {
    "$PKG": "file:$SRC",
    "com.unity.test-framework": "1.6.0"
  },
  "testables": ["$PKG"]
}
JSON
OUT="$SRC/artifacts~"
mkdir -p "$OUT"
"$UNITY" test "$HOST" --mode EditMode --report-format nunit,junit -o "$OUT/results.xml" --junit-output "$OUT/junit.xml"
