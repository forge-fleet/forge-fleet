#!/usr/bin/env bash
# Verify the PoC image builds for linux/amd64 and linux/arm64 and that the published manifest
# lists both (SPEC §3 "AMD64 and ARM64 are equal, verifiable targets", §21 M0 gate 3).
#
# Three modes:
#   ./scripts/m0/verify-multiarch.sh                  build the gateway locally, inspect the index
#   ./scripts/m0/verify-multiarch.sh --target pi      build one stage of images/agent-pi
#   ./scripts/m0/verify-multiarch.sh --push ghcr.io/owner/repo:tag
#                                                     build, push, then inspect the registry
#                                                     manifest the way a pulling node sees it
#
# Every mode refuses to pass unless the produced index really contains one image manifest per
# architecture; the extra entries buildx adds are attestation manifests and are not counted.
#
# --push applies to the gateway only. The agent images are pushed by
# .github/workflows/agent-images.yml, which builds both agent stages for both architectures.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image="forgefleet/gateway:$(date -u +%Y%m%d)-m0"
push_ref=""
target=""
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

if [[ "${1:-}" == "--push" && -n "${2:-}" ]]; then
  push_ref="$2"
elif [[ "${1:-}" == "--target" && -n "${2:-}" ]]; then
  target="$2"
  # A target selects the agent image's Dockerfile and its own tag; the gateway is the default so
  # the original invocation keeps working.
  image="forgefleet/agent-pi:${target}-$(date -u +%Y%m%d)-m0"
fi

if [[ -n "$target" ]]; then
  dockerfile="$repo_root/images/agent-pi/Dockerfile"
  context="$repo_root/images/agent-pi"
  target_args=(--target "$target")
else
  dockerfile="$repo_root/images/gateway/Dockerfile"
  context="$repo_root"
  target_args=()
fi

echo "== building for linux/amd64,linux/arm64"
if [[ -n "$push_ref" ]]; then
  docker buildx build \
    --file "$dockerfile" \
    "${target_args[@]}" \
    --platform linux/amd64,linux/arm64 \
    --tag "$image" \
    --tag "$push_ref" \
    --push \
    "$context"

  echo "== registry manifest for $push_ref"
  docker buildx imagetools inspect "$push_ref" --raw > "$workdir/manifest.json"
  manifest_source="registry manifest for $push_ref"
else
  out="$(mktemp -d)"
  trap 'rm -rf "$out" "$workdir"' EXIT

  docker buildx build \
    --file "$dockerfile" \
    "${target_args[@]}" \
    --platform linux/amd64,linux/arm64 \
    --tag "$image" \
    --output "type=oci,dest=$out/image.tar" \
    "$context"

  echo "== OCI index for $image"
  tar -xf "$out/image.tar" -C "$out"
  # The top-level index points at a nested index that carries the per-platform manifests.
  index_digest="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["manifests"][0]["digest"].split(":")[1])' "$out/index.json")"
  cp "$out/blobs/sha256/$index_digest" "$workdir/manifest.json"
  manifest_source="local OCI archive for $image"
fi

echo "== platforms present in the $manifest_source"
platforms="$(python3 "$repo_root/scripts/m0/manifest_platforms.py" "$workdir/manifest.json")"
echo "$platforms" | sed 's/^/  /'

failures=0
for required in linux/amd64 linux/arm64; do
  if grep -qx "$required" <<<"$platforms"; then
    echo "  PASS  $required present"
  else
    echo "  FAIL  $required missing"
    failures=$((failures + 1))
  fi
done

if [[ "$failures" -ne 0 ]]; then
  echo "multi-architecture verification FAILED"
  exit 1
fi

echo "multi-architecture verification PASSED"
