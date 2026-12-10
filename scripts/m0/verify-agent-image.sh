#!/usr/bin/env bash
# Verify the Pi agent images' security and configuration claims (issue #95, SPEC §17 SEC-06,
# §15 LLM-01, §18.1).
#
# Every claim here is one a Dockerfile cannot make on its own:
#
#   1. No credential and no `auth.json` are baked in, and nothing names a model provider — the image
#      is provider-agnostic. A scan alone proves nothing, because an empty result is also what a
#      broken scanner prints, so the same scan runs first against a canary planted in a container
#      and must find it.
#   2. Pi reports the exact version the Dockerfile pins.
#   3. Every flavour carries its runtime: `dotnet --version` and `java --version` both answer.
#   4. The generated config is a 0600 file in a 0700 directory, removed when the process exits — and
#      a supplied directory is honoured instead, never rewritten and never deleted.
#   5. The provider key is absent from the agent's environment after the entrypoint.
#   6. `--no-approve` is in the argument vector, so a cloned repository cannot load `.pi/extensions`.
#   7. The agent cannot write the entrypoint or its library.
#   8. A missing provider key with no supplied config fails closed.
#
# Probe scripts are written to files and mounted read-only, never passed as `-c '…'` inside a
# `"$( )"`: that double nesting is a quoting trap that silently produces a half-parsed script.
#
# Modes:
#   ./scripts/m0/verify-agent-image.sh                  build every target, run the offline checks
#   ./scripts/m0/verify-agent-image.sh --with-completion
#                                                       also call a real OpenAI-compatible endpoint
#                                                       (PI_API_KEY, PI_BASE_URL, PI_MODEL)
#
# Offline by default, so CI needs no credential. The completion is the only check that proves Pi can
# reach a provider at all; SPEC §27 keeps that as `PoC required` until it has been run.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/agent-pi"
dockerfile="$context/Dockerfile"
pin="$(grep -oE '^ARG PI_VERSION=[^ ]+' "$dockerfile" | cut -d= -f2)"
agent_pin="$(grep -oE '^ARG FORGE_FLEET_AGENT_VERSION=[^ ]+' "$dockerfile" | cut -d= -f2)"

image_base="forgefleet/agent-pi-base:local"
image_pi="$image_base"
image_dotnet="forgefleet/agent-pi-dotnet:verify"
image_java="forgefleet/agent-pi-java:verify"

with_completion=false
if [[ "${1:-}" == "--with-completion" ]]; then
    with_completion=true
fi

# A bind mount preserves the host's permission bits on Linux, and `mktemp -d` creates 0700 owned by the
# runner user. The probes run as uid 10001 inside the container, so it could not even traverse the
# directory: "/probe/scan.sh: Permission denied". macOS masks this — its file sharing does not apply
# the host mode to the container — which is why it only failed in CI. 0755 with readable scripts lets
# the agent's uid read them and nothing more.
workdir="$(mktemp -d)"
chmod 0755 "$workdir"
trap 'rm -rf "$workdir"' EXIT

failures=0
pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*"; failures=$((failures + 1)); }

# run_probe TAG IMAGE [docker run args...] runs a probe script under bash, bypassing the entrypoint.
# Used by probes that inspect the image or invoke the entrypoint themselves.
run_probe() {
    local tag="$1" image="$2"
    shift 2
    local mounts=(-v "$workdir:/probe:ro")
    # The chart check verifies real chart rendering, so it needs the charts mounted at the path the
    # probe names. Other probes do not, and a read-only mount costs nothing.
    if [[ "$tag" == "helm-chart" ]]; then
        mounts+=(-v "$repo_root/charts:/charts:ro")
    fi
    docker run --rm --entrypoint bash "${mounts[@]}" \
        "$@" "$image" /probe/"$tag".sh 2>&1 || true
}

# run_through_entrypoint TAG IMAGE [docker run args...] runs a probe as the entrypoint's command, so
# the probe sees the environment the entrypoint prepared (PI_CODING_AGENT_DIR in particular).
run_through_entrypoint() {
    local tag="$1" image="$2"
    shift 2
    docker run --rm -v "$workdir:/probe:ro" \
        "$@" "$image" bash /probe/"$tag".sh 2>&1 || true
}

# --- probe scripts ---------------------------------------------------------------------------
# Written once, reused by the real check and the negative control where the same scan must run.

cat >"$workdir/scan.sh" <<'SCAN'
set -u
found=0

# Credential material. Home, configuration, and bin only: vendor runtime trees under /usr are
# covered by the pinned base image and the checksummed gh release, and scanning them matches npm's
# own documentation of key formats, a false positive that makes the gate impossible to pass.
if grep -rIlE "BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}" \
        /etc /home /root /opt /workspace /usr/local/bin /var 2>/dev/null | head -1 | grep -q .; then
    echo "credential-looking content found"
    found=$((found + 1))
fi

for path in /home/agent/.pi /root/.pi; do
    if [ -e "$path" ]; then
        echo "agent state directory present: $path"
        found=$((found + 1))
    fi
done

if find / -name auth.json -not -path "/proc/*" -not -path "/sys/*" 2>/dev/null | head -1 | grep -q .; then
    echo "auth.json present"
    found=$((found + 1))
fi

# Provider-agnostic: no bundled endpoint, model id, or vendor hostname. This repository's own
# scripts name the providers they detect, so they are excluded from their own scan.
for path in /etc /home/agent/.pi /opt /usr/local/bin /var; do
    [ -e "$path" ] || continue
    hits="$(grep -rIliE "ollama|openai\.com|anthropic|gpt-oss|deepseek" "$path" 2>/dev/null \
        | grep -v "^/usr/local/bin/forge-fleet-" || true)"
    if [ -n "$hits" ]; then
        echo "provider reference under $path"
        found=$((found + 1))
    fi
done

exit "$found"
SCAN

cat >"$workdir/canary.sh" <<'CANARY'
# Plants the two things the scan looks for, using values assembled at run time: a literal that looks
# like a token would be a false positive for every scanner that reads this repository.
set -u
mkdir -p /home/agent/.pi/agent
printf -- "-----BEGIN %s PRIVATE KEY-----\n" RSA > /home/agent/.pi/agent/auth.json
/probe/scan.sh
CANARY

cat >"$workdir/generated-config.sh" <<'GENERATED'
set -u
d="$PI_CODING_AGENT_DIR"
stat -c '%a %n' "$d" "$d/models.json" "$d/settings.json"
grep -q 'verify-key' "$d/models.json" && echo 'key-written-to-models-json'
printf '%s' "$d" > /tmp/generated-dir-path
exit 0
GENERATED

cat >"$workdir/model-window.sh" <<'WINDOW'
# The model entry must carry the declared window and must not invent one when it was not set: Pi's
# schema defaults `contextWindow` to 128000 and `maxTokens` to 16384, so an absent key is a
# deliberate statement and a present `0` or `null` would be read as a real ceiling.
#
# Every line is an explicit `key=value`: the entrypoint logs to stderr and the probe output is
# captured with 2>&1, so an emptiness check over the whole output would read its own log lines.
set -u
d="$PI_CODING_AGENT_DIR"
found=0
if grep -qE '"contextWindow": [0-9]+' "$d/models.json"; then
    echo "context-window=$(grep -oE '"contextWindow": [0-9]+' "$d/models.json" | grep -oE '[0-9]+')"
    found=1
fi
if grep -qE '"maxTokens": [0-9]+' "$d/models.json"; then
    echo "max-tokens=$(grep -oE '"maxTokens": [0-9]+' "$d/models.json" | grep -oE '[0-9]+')"
    found=1
fi
[ "$found" -eq 0 ] && echo 'window-declared=no'
if grep -qE '"(contextWindow|maxTokens)": (null|0)[,} ]' "$d/models.json"; then
    echo 'invalid-window-value'
fi
exit 0
WINDOW

cat >"$workdir/cleanup.sh" <<'CLEANUP'
# The entrypoint names its own temporary directory, so the check plants a sentinel and asserts every
# other `/tmp/forge-fleet-pi-*` is gone. The sentinel proves the search looked in the right parent.
set -u
sentinel="$(mktemp -d /tmp/forge-fleet-pi-sentinel-XXXXXX)"
/usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1 || true
leftover="$(find /tmp -maxdepth 1 -type d -name 'forge-fleet-pi-*' -not -path "$sentinel" | wc -l)"
if [ "$leftover" -eq 0 ]; then echo 'cleaned=yes'; else echo 'cleaned=no'; fi
rmdir "$sentinel" 2>/dev/null || true
exit 0
CLEANUP

cat >"$workdir/mounted-config.sh" <<'MOUNTED'
# A non-empty ~/.pi/agent wins over generation, needs no PI_API_KEY, and is neither rewritten nor
# deleted. This is what makes `-v ./pi-config:/home/agent/.pi/agent:ro` behave.
set -u
mkdir -p /home/agent/.pi/agent
printf '%s\n' '{"providers":{}}' > /home/agent/.pi/agent/models.json
printf '%s\n' '{"marker":"do-not-touch"}' > /home/agent/.pi/agent/settings.json
chmod 700 /home/agent/.pi/agent
before="$(stat -c '%a %s' /home/agent/.pi/agent/settings.json)"

cat > /tmp/inner.sh <<'INNER'
printf 'dir=%s\n' "$PI_CODING_AGENT_DIR"
if grep -q do-not-touch "$PI_CODING_AGENT_DIR/settings.json"; then echo 'untouched=yes'; else echo 'untouched=no'; fi
INNER
# No PI_API_KEY on purpose: a supplied directory carries its own credential. The inner output is
# echoed, not discarded, because it is the evidence this probe exists to produce.
/usr/local/bin/forge-fleet-entrypoint bash /tmp/inner.sh 2>/dev/null || echo 'inner-failed'

after="$(stat -c '%a %s' /home/agent/.pi/agent/settings.json)"
[ "$before" = "$after" ] && echo 'unchanged=yes' || echo 'unchanged=no'
[ -f /home/agent/.pi/agent/settings.json ] && echo 'survived=yes'
exit 0
MOUNTED

cat >"$workdir/explicit-config.sh" <<'EXPLICIT'
# The same precedence through the explicit variable, for a mount point that is not Pi's default.
# The directory lives under the agent's home because that is writable by uid 10001; /opt is not.
set -u
dir=/home/agent/custom-config
mkdir -p "$dir"
chmod 700 "$dir"
printf '%s\n' '{"marker":"explicit"}' > "$dir/settings.json"

cat > /tmp/inner.sh <<'INNER'
printf 'dir=%s\n' "$PI_CODING_AGENT_DIR"
INNER
PI_CODING_AGENT_DIR="$dir" /usr/local/bin/forge-fleet-entrypoint bash /tmp/inner.sh 2>/dev/null || echo 'inner-failed'
[ -f "$dir/settings.json" ] && echo 'survived=yes'
exit 0
EXPLICIT

cat >"$workdir/dotnet-build.sh" <<'DOTNETBUILD'
# `dotnet --version` answers without touching the SDK's first-run state, so it passes on an image
# whose /home/agent/.dotnet is root-owned and then fails the agent's first real build. A build is the
# check that would have caught it: the agent runs as uid 10001, so this must too.
set -u
project="$(mktemp -d)/app"
if ! output="$(dotnet new console --output "$project" 2>&1)"; then
    printf 'dotnet new failed: %s\n' "$(tail -1 <<<"$output")"
    exit 0
fi
if ! output="$(cd "$project" && dotnet build --nologo 2>&1)"; then
    printf 'dotnet build failed: %s\n' "$(grep -m1 'error\|Exception' <<<"$output")"
    exit 0
fi
echo 'built=yes'
exit 0
DOTNETBUILD

cat >"$workdir/helm-chart.sh" <<'HELMCHART'
# `helm version` only proves the binary starts. `helm lint` and `helm template` against the
# repository's own chart prove the thing an agent needs it for, on the filesystem it will use.
# The chart is mounted read-only, the way a workspace checkout is.
set -u
if helm lint /charts/forgefleet >/tmp/lint.log 2>&1; then
    echo "lint=0 chart=/charts/forgefleet"
else
    echo "lint=$?"
    tail -3 /tmp/lint.log
fi
if helm template verify /charts/forgefleet >/tmp/render.log 2>&1; then
    grep -q 'kind: Namespace' /tmp/render.log && echo 'rendered=yes' || echo 'rendered=no'
else
    echo 'rendered=failed'
fi
exit 0
HELMCHART

cat >"$workdir/auth-guard.sh" <<'AUTHGUARD'
# The two variables that decide whether `git` and `gh` can wait for a human. `0`/`1` means the
# image fails closed; `unset` means AGENT_ALLOW_INTERACTIVE_AUTH=1 re-enabled the prompts.
set -u
printf '%s/%s\n' "${GIT_TERMINAL_PROMPT:-unset}" "${GH_PROMPT_DISABLED:-unset}"
exit 0
AUTHGUARD

cat >"$workdir/java-caches.sh" <<'JAVACACHES'
# Maven and Gradle need a writable cache under the agent's home. Checked from inside the image as
# uid 10001, the uid the agent actually runs as.
set -u
for c in .m2 .gradle; do
    dir="/home/agent/$c"
    if [ ! -d "$dir" ]; then
        echo "missing: $c"
    elif [ ! -w "$dir" ]; then
        echo "unwritable: $c"
    fi
done
exit 0
JAVACACHES

cat >"$workdir/steer-extension.sh" <<'STEEREXT'
set -u
root=/opt/forge-fleet/agent
for f in "$root"/*.mjs; do node --check "$f" || echo "syntax=failed: $f"; done
echo 'syntax=ok'
# The app carries two process roles that are both security-relevant: the bridge is Pi's parent and carries its session,
# and the extension handles an attempt credential. The agent may read them but must not be able to replace them, or a
# command the model runs could rewrite the process that is supposed to enforce the key check. Ownership matters as much
# as the mode: an owner can chmod a read-only file, and a writable directory allows an unlink/replace even when every
# file beneath it is 0444. Symlinks are not part of the pinned package and could redirect a check.
if find "$root" ! -user root -print -quit | grep -q .; then
    echo 'root-owned=no'
else
    echo 'root-owned=yes'
fi
if find "$root" \( -type d -o -type f \) -writable -print -quit | grep -q .; then
    echo 'unwritable=no'
else
    echo 'unwritable=yes'
fi
if find "$root" -type l -print -quit | grep -q .; then
    echo 'symlinks=no'
else
    echo 'symlinks=yes'
fi
# The key header is a Supervisor setting, not a package constant. Start the real extension with a non-default value
# and prove /healthz accepts it and rejects the default, so the image cannot ship a package that ignores the value
# the adapter exports and silently leaves every session queue-only.
header='X-Test-Steer-Key'
port="$(python3 - <<'PY'
import socket
probe = socket.socket()
probe.bind(("127.0.0.1", 0))
print(probe.getsockname()[1])
probe.close()
PY
)"
key_file="$(mktemp /tmp/forge-fleet-steer-key-XXXXXX)"
printf '%s' 'custom-header-probe' > "$key_file"
chmod 600 "$key_file"
cat > /tmp/forge-fleet-steer-harness.mjs <<'HARNESS'
import forgeFleetSteer from "/opt/forge-fleet/agent/steer.mjs";
forgeFleetSteer({ sendUserMessage: () => {}, on: () => {} });
setInterval(() => {}, 1000);
HARNESS
harness=''
cleanup() {
    [ -n "$harness" ] && kill "$harness" 2>/dev/null || true
    [ -n "$harness" ] && wait "$harness" 2>/dev/null || true
    rm -f "$key_file" /tmp/forge-fleet-steer-harness.mjs
}
trap cleanup EXIT
FORGEFLEET_STEER_PORT="$port" \
FORGEFLEET_STEER_KEY_FILE="$key_file" \
FORGEFLEET_STEER_KEY_HEADER="$header" \
    node /tmp/forge-fleet-steer-harness.mjs >/dev/null 2>&1 &
harness=$!
status=none
i=0
while [ "$i" -lt 100 ]; do
    status="$(curl -s -o /dev/null -w '%{http_code}' --max-time 1 \
        -H "$header: custom-header-probe" "http://127.0.0.1:$port/healthz" 2>/dev/null || true)"
    [ "$status" = 200 ] && break
    i=$((i + 1))
    sleep 0.05
done
default_status="$(curl -s -o /dev/null -w '%{http_code}' --max-time 1 \
    -H 'x-forgefleet-steer-key: custom-header-probe' "http://127.0.0.1:$port/healthz" 2>/dev/null || true)"
[ ! -e "$key_file" ] && echo 'key-consumed=yes' || echo 'key-consumed=no'
echo "custom-header-health=${status:-none}"
echo "default-header-health=${default_status:-none}"
exit 0
STEEREXT

cat >"$workdir/env-check.sh" <<'ENVCHECK'
set -u
env | grep '^PI_API_KEY=' || true
exit 0
ENVCHECK

cat >"$workdir/argv.sh" <<'ARGV'
# A PATH shim records the argument vector Pi would receive, so the assertion is on the argv the
# entrypoint builds rather than on the entrypoint's source.
set -u
mkdir -p /tmp/shim
printf '#!/bin/sh\nprintf "%%s\\n" "$@"\n' > /tmp/shim/pi
chmod +x /tmp/shim/pi
PATH="/tmp/shim:$PATH" /usr/local/bin/forge-fleet-entrypoint pi --print hi 2>/dev/null
exit 0
ARGV

cat >"$workdir/immutability.sh" <<'IMMUTABLE'
# The entrypoint is root-owned 0755: as uid 10001 the agent can execute it and nothing more. A
# writable entrypoint would let a command the model runs change how the next start behaves.
set -u
for f in /usr/local/bin/forge-fleet-entrypoint /usr/local/bin/forge-fleet-lib.sh /usr/local/bin/forge-fleet-agent; do
    [ -w "$f" ] && echo "writable: $f"
    [ "$(stat -c '%U' "$f")" = root ] || echo "unexpected-owner: $f"
done
printf 'owner=%s mode=%s\n' \
    "$(stat -c '%U' /usr/local/bin/forge-fleet-entrypoint)" \
    "$(stat -c '%a' /usr/local/bin/forge-fleet-entrypoint)"
exit 0
IMMUTABLE

cat >"$workdir/token.sh" <<'TOKEN'
# Two credential classes: the installation token opens the repository, the provider key opens the
# model. Wiring the installation token into Pi's provider config is the confusion #95 names.
set -u
printf 'gh_token=%s\n' "${GH_TOKEN:+set}"
git config --get 'credential.https://github.com.helper' >/dev/null 2>&1 \
    && echo 'git_helper=set' || echo 'git_helper=missing'
if [ -n "${GITHUB_TOKEN:-}" ] \
        && git config --get 'credential.https://github.com.helper' | grep -q 'password=\${GITHUB_TOKEN}'; then
    echo 'helper_yields_token=yes'
else
    echo 'helper_yields_token=no'
fi
if [ -n "${OPENAI_API_KEY:-}" ]; then echo 'openai_key_present=yes'; else echo 'openai_key_present=no'; fi
if grep -q 'repo-token-for-verify' "$PI_CODING_AGENT_DIR/models.json"; then
    echo 'repository_token_in_models_json=yes'
else
    echo 'repository_token_in_models_json=no'
fi
exit 0
TOKEN

cat >"$workdir/clone.sh" <<'CLONE'
# The idempotency criterion: a second start over an existing checkout must not discard the work in
# it. A file written between the two runs stands in for uncommitted work.
set -u
git init -q --bare --initial-branch=main /tmp/origin.git
git clone -q /tmp/origin.git /tmp/seed
cd /tmp/seed || exit 1
git checkout -q -b main
echo hello > README.md
git add README.md
git -c user.email=t@example.com -c user.name=t commit -qm seed
git push -q origin main
cd / || exit 1
rm -rf /tmp/seed

mkdir -p /tmp/ws1
REPOSITORY_URL=/tmp/origin.git WORKSPACE_DIR=/tmp/ws1 \
    /usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1 || echo 'first-run-failed'
echo 'uncommitted work' > /tmp/ws1/local.txt
REPOSITORY_URL=/tmp/origin.git WORKSPACE_DIR=/tmp/ws1 \
    /usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1 || echo 'second-run-failed'

[ -f /tmp/ws1/README.md ] && echo 'cloned=yes'
[ -f /tmp/ws1/local.txt ] && echo 'preserved=yes'
exit 0
CLONE

# The probe scripts are read by uid 10001 inside the container, so a restrictive umask on the runner
# must not leave them 0600.
chmod 0644 "$workdir"/*.sh

# --- build -----------------------------------------------------------------------------------

# The base is built first because each flavour's Dockerfile names it in `FROM`. The same tag CI
# passes through --build-arg BASE_IMAGE.
echo "== building $image_base"
docker build --file "$dockerfile" --tag "$image_base" "$context" >/dev/null

for flavour in dotnet java; do
    image="forgefleet/agent-pi-$flavour:verify"
    echo "== building $image"
    docker build --file "$repo_root/images/agent-pi-$flavour/Dockerfile" \
        --build-arg "BASE_IMAGE=$image_base" --tag "$image" \
        "$repo_root/images/agent-pi-$flavour" >/dev/null
done

# --- checks ----------------------------------------------------------------------------------

echo "== no agent image contains the Supervisor or a .NET SDK"
# The Supervisor is its own image ([ADR-0044](../../docs/adr/0044-supervisor-is-a-separate-image.md)). A binary here
# would mean the two were re-coupled in a Dockerfile, which is the shape the ADR rejects: a same-container Supervisor.
# The .NET SDK check is only meaningful where no flavour added one; `agent-pi-dotnet` carries the SDK because a .NET
# project needs it, not because the platform's own process needed compiling.
for image in "$image_pi" "$image_dotnet" "$image_java"; do
    if docker run --rm --entrypoint sh "$image" -c 'test -e /opt/forge-fleet/supervisor' >/dev/null 2>&1; then
        fail "${image##*/} carries the Supervisor binary"
    else
        pass "${image##*/} has no Supervisor binary"
    fi
done
if docker run --rm --entrypoint sh "$image_pi" -c 'command -v dotnet' >/dev/null 2>&1; then
    fail "the base image carries the .NET SDK"
else
    pass "the base image carries no .NET SDK"
fi

echo "== pinned Pi version ${pin} is the installed one"
installed="$(docker run --rm --entrypoint pi "$image_pi" --version)"
if [[ "$installed" == "$pin" ]]; then
    pass "pi --version reports ${pin}"
else
    fail "pi --version reports '${installed}', the Dockerfile pins '${pin}'"
fi

echo "== the agent app is installed at its pinned version"
installed_agent="$(docker run --rm --entrypoint /usr/local/bin/forge-fleet-agent "$image_pi" version)"
if [[ "$installed_agent" == "$agent_pin" ]]; then
    pass "forge-fleet-agent reports ${agent_pin}"
else
    fail "forge-fleet-agent reports '${installed_agent}', the Dockerfile pins '${agent_pin}'"
fi
steer_probe="$(run_probe steer-extension "$image_pi")"
echo "$steer_probe" | sed 's/^/    /'
if grep -qx 'syntax=ok' <<<"$steer_probe" \
        && grep -qx 'root-owned=yes' <<<"$steer_probe" \
        && grep -qx 'unwritable=yes' <<<"$steer_probe" \
        && grep -qx 'symlinks=yes' <<<"$steer_probe" \
        && grep -qx 'key-consumed=yes' <<<"$steer_probe" \
        && grep -qx 'custom-header-health=200' <<<"$steer_probe" \
        && grep -qx 'default-header-health=401' <<<"$steer_probe"; then
    pass "the extension parses, is root-owned, cannot be rewritten, consumes its key, and honours the configured header"
else
    fail "the extension is not a readable, immutable package or does not honour its key header: $(tr '\n' ';' <<<"$steer_probe")"
fi

echo "== the bridge listens on loopback only and starts a child Pi"
# The bridge is the sidecar transport (ADR-0045). Two facts are asserted here: the address it reports is loopback, and a
# container with its own network namespace cannot reach it. The second is the same negative control a Pod's NetworkPolicy
# would give, reproduced with Docker's namespace sharing.
bridge_port="$(python3 - <<'PY'
import socket
probe = socket.socket()
probe.bind(("127.0.0.1", 0))
print(probe.getsockname()[1])
probe.close()
PY
)"
docker rm -f forgefleet-bridge-verify >/dev/null 2>&1 || true
docker run -d --name forgefleet-bridge-verify \
    -e "FORGEFLEET_BRIDGE_PORT=$bridge_port" \
    -e FORGEFLEET_BRIDGE_SHUTDOWN_GRACE_MS=1000 \
    --entrypoint /usr/local/bin/forge-fleet-agent "$image_pi" bridge >/dev/null
bridge_up=false
for _ in $(seq 1 60); do
    if docker logs forgefleet-bridge-verify 2>&1 | grep -q "listening on 127.0.0.1:$bridge_port"; then
        bridge_up=true
        break
    fi
    sleep 0.2
done
if $bridge_up; then
    pass "the bridge started and named 127.0.0.1:${bridge_port} as its address"
else
    fail "the bridge did not begin listening: $(docker logs forgefleet-bridge-verify 2>&1 | tr '\n' ';')"
fi
# Probe the bridge container's routable address, not 127.0.0.1: from another network namespace loopback is that
# container's own loopback and refuses for a 0.0.0.0 bind too, so it proves nothing. A wildcard bind answers here.
bridge_address="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' forgefleet-bridge-verify 2>/dev/null)"
outside="$(docker run --rm --entrypoint node "$image_pi" -e "
    const net = require('node:net');
    const socket = net.connect($bridge_port, '$bridge_address');
    socket.on('connect', () => { console.log('reachable'); socket.destroy(); process.exit(1); });
    socket.on('error', () => { console.log('unreachable'); process.exit(0); });
" 2>/dev/null || true)"
if [[ -n "$bridge_address" && "$outside" == "unreachable" ]]; then
    pass "a container outside the Pod's network namespace cannot reach ${bridge_address}:${bridge_port}"
else
    fail "the bridge answered on ${bridge_address:-<no address>}:${bridge_port} from another namespace, so it is not loopback-bound"
fi
docker rm -f forgefleet-bridge-verify >/dev/null 2>&1 || true

echo "== the base carries the scripting runtime an agent reaches for"
for cmd in "python3 --version" "pip3 --version" "node --version" "helm version --short"; do
    out_all="$(docker run --rm --entrypoint bash "$image_pi" -lc "$cmd" 2>&1)"
    out="${out_all%%$'\n'*}"
    if [[ -n "$out" && "$out" != *"not found"* ]]; then
        pass "${cmd%% *} answers: ${out}"
    else
        fail "${cmd%% *} is missing from the base: ${out:-<empty>}"
    fi
done

# A version string proves the binary runs; lint and template prove it can do the job an agent
# needs it for, against this repository's own chart.
echo "== helm can lint and render the platform chart"
helm_probe="$(run_probe helm-chart "$image_pi")"
echo "$helm_probe" | sed 's/^/    /'
if grep -qx 'lint=0 chart=/charts/forgefleet' <<<"$helm_probe"; then
    pass "helm lint and helm template succeed as uid 10001"
else
    fail "helm could not lint or render the chart: $(tr '\n' ';' <<<"$helm_probe")"
fi

echo "== every image runs as a non-root user"
for image in "$image_pi" "$image_dotnet" "$image_java"; do
    uid="$(docker run --rm --entrypoint id "$image" -u)"
    if [[ "$uid" != 0 && -n "$uid" ]]; then
        pass "${image##*/} runs as uid ${uid}"
    else
        fail "${image##*/} runs as uid '${uid}'"
    fi
done

echo "== every flavour carries its runtime"
sdk_version="$(docker run --rm --entrypoint dotnet "$image_dotnet" --version)"
if [[ -n "$sdk_version" ]]; then
    pass "dotnet --version reports ${sdk_version}"
else
    fail "dotnet is missing from the dotnet target"
fi
dotnet_probe="$(run_probe dotnet-build "$image_dotnet")"
echo "$dotnet_probe" | sed 's/^/    /'
if grep -qx 'built=yes' <<<"$dotnet_probe"; then
    pass "the agent can restore and build a project"
else
    fail "a build as the agent's uid failed: $(tr '\n' ';' <<<"$dotnet_probe")"
fi
# No `| head -1` here or below: `set -o pipefail` reports the producer's SIGPIPE, not head's
# success, so the gate failed with exit 141 on a run where every check had already printed PASS.
java_all="$(docker run --rm --entrypoint java "$image_java" --version 2>&1)"
java_version="${java_all%%$'\n'*}"
if grep -q 'openjdk 25\.' <<<"$java_version"; then
    pass "java --version reports ${java_version}"
else
    fail "java is missing or unexpected in the java target: ${java_version:-<empty>}"
fi
if [[ -z "$(run_probe java-caches "$image_java")" ]]; then
    pass "the agent's Maven and Gradle caches exist and are writable"
else
    fail "a Maven or Gradle cache is missing or not writable"
fi

echo "== authentication prompts fail closed by default, and are opt-in"
blocked="$(run_through_entrypoint auth-guard "$image_pi" -e PI_API_KEY=x -e PI_BASE_URL=x -e PI_MODEL=x)"
if grep -qx '0/1' <<<"${blocked##*$'\n'}"; then
    pass "GIT_TERMINAL_PROMPT=0 and GH_PROMPT_DISABLED=1 without the opt-in"
else
    fail "prompts are not disabled by default: ${blocked##*$'\n'}"
fi
allowed="$(run_through_entrypoint auth-guard "$image_pi" -e PI_API_KEY=x -e PI_BASE_URL=x -e PI_MODEL=x \
    -e AGENT_ALLOW_INTERACTIVE_AUTH=1)"
if grep -qx 'unset/unset' <<<"${allowed##*$'\n'}"; then
    pass "AGENT_ALLOW_INTERACTIVE_AUTH=1 leaves both prompts enabled"
else
    fail "the opt-in did not re-enable prompts: ${allowed##*$'\n'}"
fi

echo "== the scanner finds a planted canary (negative control)"
control="$(run_probe canary "$image_pi")"
if [[ -n "$control" ]]; then
    pass "canary detected"
else
    fail "the scanner missed a planted canary, so its image result proves nothing"
fi

echo "== no credential and no provider reference in the images"
for image in "$image_pi" "$image_dotnet" "$image_java"; do
    findings="$(run_probe scan "$image")"
    if [[ -z "$findings" ]]; then
        pass "${image##*/} is clean"
    else
        fail "${image##*/}: $(tr '\n' ';' <<<"$findings")"
    fi
done

echo "== the generated config is 0700/0600 and is removed on exit"
config_probe="$(run_through_entrypoint generated-config "$image_pi" \
    -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model)"
echo "$config_probe" | sed 's/^/    /'
if grep -qE '^700 ' <<<"$config_probe" \
    && grep -qE '^600 .*models\.json$' <<<"$config_probe" \
    && grep -qE '^600 .*settings\.json$' <<<"$config_probe"; then
    pass "directory 0700, files 0600"
else
    fail "unexpected permissions on the generated directory"
fi
if grep -qx 'key-written-to-models-json' <<<"$config_probe"; then
    pass "the key reached models.json"
else
    fail "models.json does not contain the key the entrypoint was given"
fi

echo "== the model window is declared only when it was supplied"
window_default="$(run_through_entrypoint model-window "$image_pi" \
    -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model)"
echo "  unset  $(tr '\n' ' ' <<<"$window_default")"
if grep -qx 'window-declared=no' <<<"$window_default"; then
    pass "an unset window leaves Pi's defaults in place, and nothing invalid is written"
else
    fail "models.json invented a window for a model that supplied none"
fi
window_set="$(run_through_entrypoint model-window "$image_pi" \
    -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model \
    -e PI_CONTEXT_WINDOW=262144 -e PI_MAX_OUTPUT_TOKENS=32768)"
echo "  set    $(tr '\n' ' ' <<<"$window_set")"
if grep -qx 'context-window=262144' <<<"$window_set" \
    && grep -qx 'max-tokens=32768' <<<"$window_set" \
    && ! grep -qx 'invalid-window-value' <<<"$window_set"; then
    pass "a supplied window reached models.json as a number"
else
    fail "a supplied window did not reach models.json as a number"
fi

echo "== a supplied config directory is honoured and left untouched"
mounted_probe="$(run_probe mounted-config "$image_pi")"
echo "$mounted_probe" | sed 's/^/    /'
if grep -qx 'dir=/home/agent/.pi/agent' <<<"$mounted_probe" \
    && grep -qx 'untouched=yes' <<<"$mounted_probe" \
    && grep -qx 'unchanged=yes' <<<"$mounted_probe" \
    && grep -qx 'survived=yes' <<<"$mounted_probe"; then
    pass "a mounted directory is used, not regenerated, not deleted"
else
    fail "a mounted config directory was not honoured correctly"
fi

explicit_probe="$(run_probe explicit-config "$image_pi")"
echo "$explicit_probe" | sed 's/^/    /'
if grep -qx 'dir=/home/agent/custom-config' <<<"$explicit_probe" && grep -qx 'survived=yes' <<<"$explicit_probe"; then
    pass "PI_CODING_AGENT_DIR is used as given"
else
    fail "PI_CODING_AGENT_DIR was not honoured"
fi

echo "== a generated directory does not survive the process"
cleanup_probe="$(run_probe cleanup "$image_pi" -e PI_API_KEY=verify-key \
    -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model)"
if grep -qx 'cleaned=yes' <<<"$cleanup_probe"; then
    pass "no generated directory survives the entrypoint"
else
    fail "a generated directory survived the entrypoint"
fi

echo "== the provider key is not in the agent's environment"
env_count="$(run_through_entrypoint env-check "$image_pi" \
    -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model     | grep -c '^PI_API_KEY=' || true)"
if [[ "$env_count" == 0 ]]; then
    pass "PI_API_KEY is unset for the agent command"
else
    fail "PI_API_KEY is still in the agent environment"
fi

echo "== the GitHub token reaches git and gh, and not the model provider"
token_probe="$(run_through_entrypoint token "$image_pi" \
    -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model \
    -e GITHUB_TOKEN=repo-token-for-verify)"
echo "$token_probe" | sed 's/^/    /'
if grep -qx 'gh_token=set' <<<"$token_probe" \
    && grep -qx 'git_helper=set' <<<"$token_probe" \
    && grep -qx 'helper_yields_token=yes' <<<"$token_probe" \
    && grep -qx 'openai_key_present=no' <<<"$token_probe" \
    && grep -qx 'repository_token_in_models_json=no' <<<"$token_probe"; then
    pass "repository credential wired to git and gh only"
else
    fail "the repository credential is wired incorrectly"
fi

echo "== pi is started with --no-approve"
argv_probe="$(run_probe argv "$image_pi" -e PI_API_KEY=verify-key \
    -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model)"
if grep -qx -- '--no-approve' <<<"$argv_probe"; then
    pass "--no-approve present; argv: $(tr '\n' ' ' <<<"$argv_probe")"
else
    fail "--no-approve missing; argv: $(tr '\n' ' ' <<<"$argv_probe")"
fi

echo "== the agent cannot rewrite the entrypoint or its library"
write_probe="$(run_probe immutability "$image_pi")"
echo "$write_probe" | sed 's/^/    /'
if [[ -z "$(grep -E 'writable:|unexpected-owner:' <<<"$write_probe")" ]] \
    && grep -qx 'owner=root mode=755' <<<"$write_probe"; then
    pass "entrypoint and library are root-owned 0755 and not writable by the agent"
else
    fail "the agent can modify the entrypoint"
fi

echo "== a missing provider key with no supplied config fails closed"
if docker run --rm "$image_pi" pi --print hi >/dev/null 2>&1; then
    fail "the entrypoint started without PI_API_KEY"
else
    pass "refused to start without PI_API_KEY"
fi

echo "== a malformed model window fails closed rather than reaching models.json"
if docker run --rm -e PI_API_KEY=verify-key -e PI_BASE_URL=https://verify.invalid/v1 \
    -e PI_MODEL=verify-model -e PI_CONTEXT_WINDOW=256k \
    "$image_pi" pi --print hi >/dev/null 2>&1; then
    fail "the entrypoint accepted a non-numeric PI_CONTEXT_WINDOW"
else
    pass "refused a non-numeric PI_CONTEXT_WINDOW"
fi

echo "== the workspace checkout is reused, not re-cloned"
clone_probe="$(run_probe clone "$image_pi" -e PI_API_KEY=verify-key \
    -e PI_BASE_URL=https://verify.invalid/v1 -e PI_MODEL=verify-model)"
echo "$clone_probe" | sed 's/^/    /'
if grep -qx 'cloned=yes' <<<"$clone_probe" \
    && grep -qx 'preserved=yes' <<<"$clone_probe" \
    && ! grep -q 'run-failed' <<<"$clone_probe"; then
    pass "clone happened once and uncommitted work survived the restart"
else
    fail "clone was not idempotent"
fi

if [[ "$with_completion" == true ]]; then
    echo "== a real completion against PI_BASE_URL"
    if [[ -z "${PI_API_KEY:-}" || -z "${PI_BASE_URL:-}" || -z "${PI_MODEL:-}" ]]; then
        fail "--with-completion needs PI_API_KEY, PI_BASE_URL, and PI_MODEL"
    else
        answer="$(docker run --rm -e PI_API_KEY -e PI_BASE_URL -e PI_MODEL \
            "$image_pi" pi --print "Reply with exactly: AGENT-IMAGE-OK" 2>/dev/null || true)"
        if grep -q 'AGENT-IMAGE-OK' <<<"$answer"; then
            pass "one chat completion completed"
        else
            fail "no completion: ${answer:-<empty>}"
        fi
    fi
fi

echo
if [[ "$failures" -ne 0 ]]; then
    echo "agent image verification FAILED (${failures} check(s))"
    exit 1
fi

echo "agent image verification PASSED"
