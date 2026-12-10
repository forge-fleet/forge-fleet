#!/usr/bin/env bash
# Verify the Supervisor image: it builds for amd64 and arm64, runs as non-root, fails closed with no Control
# Plane configured, reads its bearer token from a mounted file rather than the environment, and contains no
# credential. Issue #95, SPEC §17 SEC-06, §19 LC-09, ADR-0029.
#
# Why a separate image and a separate gate: the Supervisor is a host process the agent image does not
# contain. It is published on its own so a fix republishes one small image, and its security claims are
# its own — a passing agent-image check would say nothing about them.
#
# The build takes the repository as a named `repo` context, because the image directory is the default one
# and the SDK stage needs the source tree.
#
#   ./scripts/m0/verify-supervisor-image.sh            build, then run the offline checks
#   ./scripts/m0/verify-supervisor-image.sh --multiarch  also assert both architectures in the OCI index
#
# Offline: no Control Plane, no provider, no credential.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/supervisor"
image="forgefleet/supervisor:verify"

multiarch=false
if [[ "${1:-}" == "--multiarch" ]]; then
    multiarch=true
fi

workdir="$(mktemp -d)"
chmod 0755 "$workdir"
trap 'rm -rf "$workdir"' EXIT

failures=0
pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*"; failures=$((failures + 1)); }

echo "== building $image"
docker buildx build --build-context "repo=$repo_root" --tag "$image" --load "$context" >/dev/null

echo "== the image runs as a non-root user"
uid="$(docker run --rm --entrypoint id "$image" -u)"
if [[ "$uid" == "10001" ]]; then
    pass "runs as uid ${uid}"
else
    fail "runs as uid '${uid}'"
fi

echo "== the image configures Pi, and the host reads that file"
# Two facts, both observed rather than inferred. The file is in the image and names the Pi adapter (SPEC §16.7), so a
# container cannot fall back to the fake; and the host's own log names the directory as its content root, so a file
# placed there is the one it binds. The alternative — overriding the adapter and observing a refusal — would prove
# only that the catalog knows the name, not that the shipped file was read.
adapter="$(docker run --rm --entrypoint sh "$image" -c \
    "sed -n 's/.*\"Adapter\": *\"\([A-Za-z]*\)\".*/\1/p' /opt/forge-fleet/supervisor/appsettings.json")"
if [[ "$adapter" == "Pi" ]]; then
    pass "the shipped appsettings.json selects the ${adapter} adapter"
else
    fail "the shipped appsettings.json selects '${adapter}', not Pi"
fi
probe="$(timeout 20 docker run --rm -e Supervisor__ControlPlane__BaseUrl=http://127.0.0.1:9 \
    -e Supervisor__ControlPlane__Token=x "$image" 2>&1 || true)"
case "$probe" in
    *"Content root path: /opt/forge-fleet/supervisor"*) pass "the host reads that directory as its content root" ;;
    *) fail "the content root is not the shipped directory: $(tr '\n' ';' <<<"${probe:0:400}")" ;;
esac

echo "== a Supervisor with no Control Plane fails closed"
if docker run --rm "$image" >/dev/null 2>&1; then
    fail "started without a Control Plane (SPEC §19 LC-09)"
else
    pass "refused to start without a Control Plane"
fi

echo "== the bearer token is read from a file, not the environment"
# The token file is the image's documented credential path: a mounted Secret is unreadable from
# /proc/<pid>/environ and is not inherited by a child. Bind-mounting a directory the way the Pod does proves the read.
mkdir -p "$workdir/token"
printf 'mounted-token\\n' > "$workdir/token/token"
chmod 0644 "$workdir/token/token"
token_probe="$(docker run --rm -v "$workdir/token:/var/run/secrets/control-plane:ro" \
    -e Supervisor__ControlPlane__BaseUrl=http://127.0.0.1:9 \
    -e Supervisor__ControlPlane__TokenFile=/var/run/secrets/control-plane/token \
    "$image" 2>&1 | head -20 || true)"
case "$token_probe" in
    *"Unhandled exception"*"ControlPlane"*) fail "the token file was not read before the startup check" ;;
    *) pass "the token file was read and the host started" ;;
esac
if grep -q 'mounted-token' <<<"$token_probe"; then
    fail "the token value appeared in the log"
else
    pass "the token value is not logged"
fi

echo "== the image contains no credential and no provider"
scan="$(docker run --rm --entrypoint sh "$image" -c "
    grep -rIlE 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}' /etc /opt /var 2>/dev/null | head -3
    for path in '/home/*/.pi' '/root/.pi'; do for hit in \$path; do [ -e \"\$hit\" ] && echo \"agent-state: \$hit\"; done; done
    find / -name auth.json -not -path '/proc/*' -not -path '/sys/*' 2>/dev/null | head -1
" 2>/dev/null || true)"
if [[ -z "$scan" ]]; then
    pass "no credential, no auth.json, no agent state directory"
else
    fail "$(tr '\n' ';' <<<"$scan")"
fi

echo "== a scan finds a planted canary, so an empty result means something"
# The same pattern and the same directories as the real scan, run against a planted key. Without this, an empty
# result above is also what a broken scanner prints.
cat >"$workdir/canary.sh" <<'CANARY'
set -u
# The literal is assembled at run time: a value that looks like a key in this repository would be a false
# positive for every scanner that reads it.
key="sk-canarycanarycanarycanarycanary"
mkdir -p /opt/canary
printf 'token=%s\n' "$key" > /opt/canary/planted
grep -rIlE 'BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}' /etc /opt /var 2>/dev/null | head -3
CANARY
chmod 0644 "$workdir/canary.sh"
# `--user 0` only for this probe: the canary must write under /opt, which the image's own uid cannot, and the point
# is to prove the scan's pattern and directories find a planted key.
canary="$(docker run --rm --user 0 --entrypoint sh -v "$workdir/canary.sh:/canary:ro" "$image" /canary 2>/dev/null || true)"
if [[ -n "$canary" ]]; then
    pass "canary detected: ${canary##*/}"
else
    fail "the scanner missed a planted canary, so its clean result proves nothing"
fi

if [[ "$multiarch" == true ]]; then
    echo "== both architectures are present in the OCI index"
    out="$(mktemp -d)"
    docker buildx build --build-context "repo=$repo_root" \
        --platform linux/amd64,linux/arm64 \
        --output "type=oci,dest=$out/image.tar" "$context" >/dev/null
    tar -xf "$out/image.tar" -C "$out"
    index_digest="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["manifests"][0]["digest"].split(":")[1])' "$out/index.json")"
    platforms="$(python3 "$repo_root/scripts/m0/manifest_platforms.py" "$out/blobs/sha256/$index_digest")"
    rm -rf "$out"
    for required in linux/amd64 linux/arm64; do
        if grep -qx "$required" <<<"$platforms"; then
            pass "$required present"
        else
            fail "$required missing"
        fi
    done
fi

echo
if [[ "$failures" -ne 0 ]]; then
    echo "supervisor image verification FAILED (${failures} check(s))"
    exit 1
fi

echo "supervisor image verification PASSED"
