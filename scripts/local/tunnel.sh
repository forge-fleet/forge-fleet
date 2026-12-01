#!/usr/bin/env bash
# Open (or refresh) the SSH local-forward that exposes the Forge Fleet K3s API on
# the host. This is only the tunnel: it never touches a kubeconfig.
#
# infrastructure/local/lima.yaml disables port forwarding on purpose, so this is
# the one host-side hole, and it listens on 127.0.0.1 only. The SSH port changes
# whenever the VM restarts, which is why `make tunnel` exists as its own step.
#
# Idempotent: a live forward is left alone; a dead listener left by a stopped VM
# is cleared and replaced.
set -euo pipefail

VM_NAME="${VM_NAME:-forgefleet}"
LOCAL_PORT="${LOCAL_PORT:-16443}"
GUEST_PORT="${GUEST_PORT:-6443}"
SSH_CONFIG="$HOME/.lima/$VM_NAME/ssh.config"

for cmd in limactl lsof ssh nc; do
  command -v "$cmd" >/dev/null 2>&1 || { echo "missing required command: $cmd" >&2; exit 1; }
done

if [[ ! -f "$SSH_CONFIG" ]]; then
  echo "No Lima instance '$VM_NAME' (missing $SSH_CONFIG). Run 'make vm-create'." >&2
  exit 1
fi

if ! limactl shell "$VM_NAME" -- true 2>/dev/null; then
  echo "Lima instance '$VM_NAME' is not running. Run 'make vm-start'." >&2
  exit 1
fi

live() {
  # A forward is live only if the guest API accepts a connection through it. An
  # open socket is not enough: a stopped VM leaves the listener behind but
  # forwards nothing. A TCP connect avoids the TLS and trust question, which is
  # the kubeconfig's concern, not the tunnel's.
  nc -z -G 3 127.0.0.1 "$LOCAL_PORT" >/dev/null 2>&1
}

if lsof -nP -iTCP:"$LOCAL_PORT" -sTCP:LISTEN >/dev/null 2>&1; then
  if live; then
    echo "Tunnel on 127.0.0.1:$LOCAL_PORT is live"
    exit 0
  fi
  echo "Replacing a dead tunnel on 127.0.0.1:$LOCAL_PORT"
  lsof -nP -iTCP:"$LOCAL_PORT" -sTCP:LISTEN -t | xargs -r kill
  sleep 1
fi

ssh -F "$SSH_CONFIG" -f -N -L "$LOCAL_PORT:127.0.0.1:$GUEST_PORT" "lima-$VM_NAME"
echo "Tunnel 127.0.0.1:$LOCAL_PORT -> $VM_NAME:$GUEST_PORT"
