#!/usr/bin/env bash
# Prove the workload egress allowlist actually discriminates.
#
# A firewall that appears to work because the target was unreachable anyway proves
# nothing, so this runs a pod that must fail on internet and LAN egress and must
# succeed on cluster DNS and in-cluster reachability. Exits non-zero on any mismatch.
#
# Uses wget, not nc: busybox `nc -z` reports success on a dropped SYN, so it cannot
# tell allowed from denied. Over plain HTTP, because wget fails fast on TLS before
# egress when the target serves no certificate for an IP literal.
set -euo pipefail

VM_NAME="${VM_NAME:-forgefleet}"
POD="forge-egress-check"
NAMESPACE="${NAMESPACE:-default}"

if ! limactl shell "$VM_NAME" -- true 2>/dev/null; then
  echo "Lima instance '$VM_NAME' is not running. Run 'make vm-start'." >&2
  exit 1
fi

k() { limactl shell "$VM_NAME" -- sudo k3s kubectl "$@"; }

k delete pod "$POD" -n "$NAMESPACE" --ignore-not-found --wait=false >/dev/null 2>&1

k run "$POD" -n "$NAMESPACE" --image=busybox:1.36 --restart=Never --command -- sh -c '
wget -T5 -q -O /dev/null http://1.1.1.1       2>/dev/null && echo "internet=REACHABLE" || echo "internet=BLOCKED"
wget -T5 -q -O /dev/null http://192.168.5.2   2>/dev/null && echo "lan=REACHABLE"      || echo "lan=BLOCKED"
nslookup kubernetes.default.svc.cluster.local >/dev/null 2>&1 && echo "dns=OK" || echo "dns=FAIL"
wget -T5 -q -O /dev/null http://10.43.0.1:443 2>/dev/null; rc=$?
# The API server answers plain HTTP with 400, which wget reports as an HTTP error but
# the TCP connection succeeded; treat anything except a timeout as reachable.
case $rc in
  124|0) echo "incluster=UNEXPECTED";;
  *)     echo "incluster=OK";;
esac
' >/dev/null

# Wait for the pod to finish rather than sleeping a fixed time.
for _ in $(seq 1 40); do
  phase=$(k get pod "$POD" -n "$NAMESPACE" -o jsonpath='{.status.phase}' 2>/dev/null || true)
  [[ "$phase" == "Succeeded" || "$phase" == "Failed" ]] && break
  sleep 2
done

out=$(k logs "$POD" -n "$NAMESPACE" 2>/dev/null || true)
k delete pod "$POD" -n "$NAMESPACE" --wait=false >/dev/null 2>&1

echo "$out"

fail=0
check() {
  if [[ "$out" != *"$1"* ]]; then
    echo "FAIL expected $1" >&2
    fail=1
  fi
}

check "internet=BLOCKED"
check "lan=BLOCKED"
check "dns=OK"
check "incluster=OK"

if [[ $fail -ne 0 ]]; then
  echo "egress check FAILED" >&2
  exit 1
fi

echo "egress check PASSED"
