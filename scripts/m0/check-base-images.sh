#!/usr/bin/env bash
# Report whether the digests pinned in the image Dockerfiles still match their base tags.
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
strict=false

if [[ "${1:-}" == "--strict" ]]; then
  strict=true
fi

# dockerfile|repository|tag — keep in step with the ARG lines in each Dockerfile. The same digest
# can appear in more than one file (the two Dockerfiles share the .NET SDK pin), which is why the
# file is part of the entry rather than assumed.
images=(
  "images/gateway/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/gateway/Dockerfile|mcr.microsoft.com/dotnet/aspnet|11.0"
  "images/agent-pi/Dockerfile|node|24-bookworm-slim"
  "images/supervisor/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/supervisor/Dockerfile|mcr.microsoft.com/dotnet/runtime-deps|11.0"
  "images/agent-pi-dotnet/Dockerfile|mcr.microsoft.com/dotnet/sdk|11.0"
  "images/agent-pi-java/Dockerfile|docker.io/library/eclipse-temurin|25-jdk-jammy"
)

stale=0

for entry in "${images[@]}"; do
  IFS='|' read -r dockerfile_rel repository tag <<<"$entry"
  dockerfile="$repo_root/$dockerfile_rel"

  # Match the name as the Dockerfile writes it, with or without an intervening tag: a pin may be
  # `name@sha256:...` or `name:tag@sha256:...`, and both name the same digest.
  bare="${repository##*/}"
  pinned="$(grep -oE "${bare}(:[^@[:space:]]+)?@sha256:[a-f0-9]+" "$dockerfile" | head -1 | sed 's/.*@//' || true)"

  if [[ -z "$pinned" ]]; then
    echo "FAIL  ${bare}: no digest pin found in ${dockerfile_rel}"
    stale=$((stale + 1))
    continue
  fi

  # The Dockerfile writes a bare name (`eclipse-temurin@sha256:...`); the tag lookup needs a
  # resolvable reference, so a bare name is qualified with the default registry.
  lookup="${repository}"
  [[ "$lookup" == */* ]] || lookup="docker.io/library/${lookup}"
  current="$(docker buildx imagetools inspect "${lookup}:${tag}" --format '{{json .Manifest}}' 2>/dev/null \
    | python3 -c 'import json,sys; print(json.load(sys.stdin)["digest"])' 2>/dev/null || true)"

  if [[ -z "$current" ]]; then
    echo "SKIP  ${repository}:${tag} — could not resolve the tag (offline?)"
    continue
  fi

  echo "${repository}:${tag}  (${dockerfile_rel})"
  echo "   pinned : ${pinned}"
  echo "   tag resolves  : ${current}"

  if [[ "$pinned" == "$current" ]]; then
    echo "   current"
  else
    echo "   STALE — the tag has moved; bump the pin in ${dockerfile_rel} deliberately"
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
