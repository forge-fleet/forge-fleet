#!/usr/bin/env bash
# Verify the PoC image builds for linux/amd64 and linux/arm64 and that the published manifest
# lists both (SPEC §3 "AMD64 and ARM64 are equal, verifiable targets", §21 M0 gate 3).
#
# Modes:
#   ./scripts/m0/verify-multiarch.sh                  build the gateway locally, inspect the index
#   ./scripts/m0/verify-multiarch.sh --agent          build images/agent-pi (the base) for both
#   ./scripts/m0/verify-multiarch.sh --supervisor     build images/supervisor for both
#   ./scripts/m0/verify-multiarch.sh --flavour java   build images/agent-pi-java for both
#   ./scripts/m0/verify-multiarch.sh --push ghcr.io/owner/repo:tag
#                                                     build, push, then inspect the registry
#                                                     manifest the way a pulling node sees it
#
# Every mode refuses to pass unless the produced index really contains one image manifest per
# architecture; the extra entries buildx adds are attestation manifests and are not counted.
#
# --push applies to the gateway only. The agent and Supervisor images are pushed by
# .github/workflows/agent-images.yml, which builds whichever image changed for both architectures.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image="forgefleet/gateway:$(date -u +%Y%m%d)-m0"
push_ref=""
target=""
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

if [[ "${1:-}" == "--push" && -n "${2:-}" ]]; then
  push_ref="$2"
elif [[ "${1:-}" == "--agent" ]]; then
  target="agent-pi"
  image="forgefleet/${target}:$(date -u +%Y%m%d)-m0"
elif [[ "${1:-}" == "--supervisor" ]]; then
  target="supervisor"
  image="forgefleet/${target}:$(date -u +%Y%m%d)-m0"
elif [[ "${1:-}" == "--flavour" && -n "${2:-}" ]]; then
  target="agent-pi-$2"
  image="forgefleet/${target}:$(date -u +%Y%m%d)-m0"
fi

if [[ "${target:-}" == "supervisor" ]]; then
  # The Supervisor compiles for both architectures from the SDK on the build platform; the repository is a named
  # context because this directory is the default one and the SDK stage needs the source tree.
  dockerfile="$repo_root/images/supervisor/Dockerfile"
  context="$repo_root/images/supervisor"
  image_args=()
  build_context=(--build-context "repo=$repo_root")
elif [[ -n "${target:-}" ]]; then
  dockerfile="$repo_root/images/${target}/Dockerfile"
  context="$repo_root/images/${target}"
  # A flavour FROMs the base, so a base that covers both platforms must exist in the local store. A
  # single-architecture base cannot satisfy a two-platform build ("no match for platform in
  # manifest"), so it is built with the same --platform as the flavour, through `--load`. An OCI
  # output cannot be used as a build input, which is why this is a separate build rather than a
  # reuse of the archive below.
  base_ref="forgefleet/agent-pi-base:multi"
  echo "== building the prerequisite base $base_ref for both platforms"
  docker buildx build --file "$repo_root/images/agent-pi/Dockerfile" \
    --platform linux/amd64,linux/arm64 --tag "$base_ref" --load \
    "$repo_root/images/agent-pi" >/dev/null
  build_context=()
  image_args=(--build-arg "BASE_IMAGE=$base_ref")
else
  dockerfile="$repo_root/images/gateway/Dockerfile"
  context="$repo_root"
  build_context=()
  image_args=()
fi

echo "== building for linux/amd64,linux/arm64"
if [[ -n "$push_ref" ]]; then
  docker buildx build \
    --file "$dockerfile" \
    ${build_context[@]+"${build_context[@]}"} \
    ${image_args[@]+"${image_args[@]}"} \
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
    ${build_context[@]+"${build_context[@]}"} \
    ${image_args[@]+"${image_args[@]}"} \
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
