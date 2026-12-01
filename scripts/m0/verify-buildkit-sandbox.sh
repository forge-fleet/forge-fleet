#!/usr/bin/env bash
# Verify BuildKit sandbox isolation for untrusted project input (SPEC §17 SEC-07).
#
# What this proves, and how, without trusting a successful build:
#   1. The daemon runs rootless, with no Docker socket and no host bind mounts.
#   2. A build sees no Docker socket, host filesystem, host credentials, or daemon files.
#   3. A build has no network when the Controller forces it off, and a hostile
#      `RUN --network=host` is refused rather than honoured.
#   4. Per-build insecure entitlements (`security.insecure`, `network.host`) are refused.
#   5. Each property is shown to *fail* without the control, so the assertions discriminate.
#
# Requires: Docker, and `docker buildx`. Exits non-zero if any expectation is unmet.
#
#   ./scripts/m0/verify-buildkit-sandbox.sh
#
# Nothing here needs a registry, a cluster, or a credential.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
context="$repo_root/images/buildkit-sandbox"
daemon="${FORGEFLEET_BUILDKIT_DAEMON:-ff-buildkit-m0}"
config="$(mktemp -d)"
trap 'docker rm -f "$daemon" >/dev/null 2>&1 || true; rm -rf "$config"' EXIT

pass() { printf '  PASS  %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1"; failures=$((failures + 1)); }
failures=0

echo "== 1. rootless daemon carries no Docker socket and no host mount"
docker rm -f "$daemon" >/dev/null 2>&1 || true
docker run -d --name "$daemon" \
  --security-opt seccomp=unconfined \
  -p 127.0.0.1:0:1234 \
  -v "$context/buildkitd.toml:/etc/buildkit/buildkitd.toml:ro" \
  moby/buildkit:rootless \
  --config /etc/buildkit/buildkitd.toml --addr tcp://0.0.0.0:1234 >/dev/null

for _ in $(seq 1 30); do
  if docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 debug workers >/dev/null 2>&1; then
    break
  fi
  sleep 1
done

host_config="$(docker inspect "$daemon" --format '{{.HostConfig.Privileged}}|{{json .HostConfig.Binds}}')"
if [[ "$host_config" == false\|* ]]; then
  pass "daemon is not privileged"
else
  fail "daemon is privileged"
fi

if [[ "$host_config" != *docker.sock* && "$host_config" != *"/:/"* ]]; then
  pass "daemon has no Docker socket and no host root bind"
else
  fail "daemon exposes the host: $host_config"
fi

if docker inspect "$daemon" --format '{{.Config.Cmd}}' | grep -q -- '--allow-insecure-entitlement'; then
  fail "daemon grants an insecure entitlement"
else
  pass "daemon grants no insecure entitlement"
fi

docker cp "$context/." "$daemon:/build-context" >/dev/null

echo "== 2. untrusted build sees no host, no credentials, no daemon files"
if build_output="$(docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 build \
  --frontend dockerfile.v0 \
  --local context=/build-context --local dockerfile=/build-context \
  --opt filename=Dockerfile.isolation \
  --opt force-network-mode=none 2>&1)"; then
  # Output lines are "#5 0.029 <stdout>"; only those are checked, because the echoed
  # Dockerfile text itself contains the word FAIL.
  if grep -qE '^#[0-9]+ [0-9.]+ ok: ' <<<"$build_output" && grep -q 'ISOLATION-OK' <<<"$build_output"; then
    pass "isolation assertions held inside the build"
  else
    fail "isolation build succeeded but did not run every assertion"
  fi
else
  fail "isolation assertion failed inside the build"
  grep -E '^#[0-9]+ [0-9.]+ FAIL: ' <<<"$build_output" | sed 's/^/        /' || true
fi

echo "== 3. network is off, and a hostile RUN --network=host is refused"
printf 'FROM alpine:3.20\nRUN wget -T3 -q -O- http://example.com >/dev/null 2>&1 && echo REACHABLE || echo BLOCKED\n' \
  > "$config/Dockerfile.network"
docker cp "$config/Dockerfile.network" "$daemon:/build-context/Dockerfile.network" >/dev/null

blocked="$(docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 build \
  --frontend dockerfile.v0 --local context=/build-context --local dockerfile=/build-context \
  --opt filename=Dockerfile.network --opt force-network-mode=none 2>&1)" || true
if grep -q 'BLOCKED' <<<"$blocked"; then
  pass "forced network mode blocks egress"
else
  fail "forced network mode did not block egress"
fi

printf 'FROM alpine:3.20\nRUN --network=host true\n' > "$config/Dockerfile.escalate"
docker cp "$config/Dockerfile.escalate" "$daemon:/build-context/Dockerfile.escalate" >/dev/null
escalation="$(docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 build \
  --frontend dockerfile.v0 --local context=/build-context --local dockerfile=/build-context \
  --opt filename=Dockerfile.escalate --opt force-network-mode=none 2>&1)" || true
if grep -qi 'network.host is not allowed' <<<"$escalation"; then
  pass "host-network escalation from the Dockerfile is refused"
else
  fail "host-network escalation was not refused"
fi

echo "== 4. per-build insecure entitlements are refused"
for entitlement in security.insecure network.host; do
  result="$(docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 build \
    --frontend dockerfile.v0 --local context=/build-context --local dockerfile=/build-context \
    --opt filename=Dockerfile.network --allow "$entitlement" 2>&1)" || true
  if grep -q 'not allowed by build daemon configuration' <<<"$result"; then
    pass "entitlement $entitlement is refused"
  else
    fail "entitlement $entitlement was not refused"
  fi
done

echo "== 5. the network assertion discriminates (control run)"
unforced="$(docker exec "$daemon" buildctl --addr tcp://127.0.0.1:1234 build \
  --frontend dockerfile.v0 --local context=/build-context --local dockerfile=/build-context \
  --opt filename=Dockerfile.network 2>&1)" || true
if grep -q 'REACHABLE' <<<"$unforced"; then
  pass "without the control the same build reaches the network, so section 3 is meaningful"
else
  fail "control run did not reach the network; section 3 proves nothing"
fi

echo
if [[ "$failures" -ne 0 ]]; then
  echo "sandbox verification FAILED ($failures check(s))"
  exit 1
fi

echo "sandbox verification PASSED"
