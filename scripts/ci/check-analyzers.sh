#!/usr/bin/env bash
#
# Fail when an analyzer reports a finding (Sxxxx from Sonar, CAxxxx from the SDK, or a compiler
# diagnostic) in a file this change touches.
#
# The whole-solution gate is `dotnet build -warnaserror` in ci.yml: it fails on any finding
# anywhere, which is what keeps `main` clean. This script answers the narrower question a
# contributor asks before pushing — "did *my* change introduce anything?" — and answers it the way
# SonarLint standalone does in the IDE, without a SonarQube server or an analysis token.
#
# Usage: scripts/ci/check-analyzers.sh [base-ref]   (default: origin/main)
#
# Severity `info` is required: Sonar defaults many rules to Info, which `--verify-no-changes`
# otherwise ignores. Untracked files are included, so a file that is not committed yet is still
# checked — that is the file most likely to be the one that fails.
set -euo pipefail

base="${1:-origin/main}"

changed=$(
  {
    # Committed on this branch since the merge base, plus working-tree edits: the two views a
    # pull request and a pre-push run need. Renames count as an addition (ACMR).
    git diff --name-only --diff-filter=ACMR "$base"...HEAD -- '*.cs'
    git diff --name-only --diff-filter=ACMR -- '*.cs'
    # New files are in neither diff until they are staged.
    git ls-files --others --exclude-standard -- '*.cs'
  } | sort -u
)

includes=()
while IFS= read -r file; do
  [ -n "$file" ] && [ -f "$file" ] && includes+=("--include=$file")
done <<< "$changed"

if [ "${#includes[@]}" -eq 0 ]; then
  echo 'check-analyzers: no changed C# files'
  exit 0
fi

echo "check-analyzers: ${#includes[@]} changed C# file(s) against ${base}"
dotnet format analyzers ForgeFleet.sln \
  --verify-no-changes \
  --severity info \
  --no-restore \
  "${includes[@]}"
