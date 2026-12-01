#!/usr/bin/env bash
# Report whether the digests pinned in images/gateway/Dockerfile still match their base tags.
#
# Why this exists: the Dockerfile pins by digest only, because a digest is what Docker resolves
# and carrying a tag as well is reported as redundant (docker:S8431). A digest does not say which
# release it is, so this script restores that information and answers the question that matters —
# "has the tag moved since we pinned?" — without guessing.
#
# A digest that no longer matches its tag is not a failure: it means a deliberate bump is due.
# This script only reports; it never rewrites the Dockerfile.
#
#   ./scripts/m0/check-base-images.sh            # report
#   ./scripts/m0/check-base-images.sh --strict   # exit non-zero when a pin is stale (for CI)

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
dockerfile="$repo_root/images/gateway/Dockerfile"
strict=false

if [[ "${1:-}" == "--strict" ]]; then
  strict=true
fi

# name|repository|tag — keep in step with the ARG lines in the Dockerfile.
images=(
  "DOTNET_SDK_IMAGE|mcr.microsoft.com/dotnet/sdk|11.0"
  "DOTNET_RUNTIME_IMAGE|mcr.microsoft.com/dotnet/aspnet|11.0"
)

stale=0

for entry in "${images[@]}"; do
  IFS='|' read -r arg repository tag <<<"$entry"

  pinned="$(grep -oE "${repository}@sha256:[a-f0-9]+" "$dockerfile" | head -1 | cut -d@ -f2 || true)"

  if [[ -z "$pinned" ]]; then
    echo "FAIL  ${repository}: no digest pin found in the Dockerfile"
    stale=$((stale + 1))
    continue
  fi

  current="$(docker buildx imagetools inspect "${repository}:${tag}" --format '{{json .Manifest}}' 2>/dev/null \
    | python3 -c 'import json,sys; print(json.load(sys.stdin)["digest"])' 2>/dev/null || true)"

  if [[ -z "$current" ]]; then
    echo "SKIP  ${repository}:${tag} — could not resolve the tag (offline?)"
    continue
  fi

  echo "${repository}:${tag}"
  echo "   ${arg} pinned : ${pinned}"
  echo "   tag resolves  : ${current}"

  if [[ "$pinned" == "$current" ]]; then
    echo "   current"
  else
    echo "   STALE — the tag has moved; bump ${arg} deliberately"
    stale=$((stale + 1))
  fi
done

echo
if [[ "$stale" -eq 0 ]]; then
  echo "base image pins are current"
  exit 0
fi

echo "${stale} pin(s) need attention"
if [[ "$strict" == true ]]; then
  exit 1
fi
