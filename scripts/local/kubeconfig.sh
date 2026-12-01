#!/usr/bin/env bash
# Point a host kubectl at the Forge Fleet K3s API over SSH.
#
# infrastructure/local/lima.yaml disables port forwarding on purpose, so the host
# reaches the API through an SSH local-forward. This does that once and installs
# a `forgefleet` context, so afterwards a bare `kubectl` talks to the VM with no
# per-command environment variable.
#
# Idempotent: a live tunnel is reused and only the generated kubeconfig is
# rewritten. Run it again (`make kubeconfig`) after a VM stop/start, because the
# SSH port changes and the old forward is dead.
#
# The kubeconfig holds the cluster-admin client certificate, so it is mode 0600.
# The guest API certificate lists 127.0.0.1, so TLS verifies normally; never add
# --insecure-skip-tls-verify.
set -euo pipefail

VM_NAME="${VM_NAME:-forgefleet}"
LOCAL_PORT="${LOCAL_PORT:-16443}"
GUEST_PORT="${GUEST_PORT:-6443}"
CONTEXT="${CONTEXT:-forgefleet}"
KUBECONFIG_PATH="${KUBECONFIG_PATH:-$HOME/.kube/forgefleet.yaml}"
MAIN_KUBECONFIG="${MAIN_KUBECONFIG:-$HOME/.kube/config}"
SSH_CONFIG="$HOME/.lima/$VM_NAME/ssh.config"

for cmd in limactl kubectl; do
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

# The tunnel is a separate concern with its own script, so `make tunnel` and this
# step cannot drift. It is idempotent and leaves a live forward alone.
LOCAL_PORT="$LOCAL_PORT" GUEST_PORT="$GUEST_PORT" VM_NAME="$VM_NAME" \
  "$(dirname "$0")/tunnel.sh"

# --- kubeconfig -----------------------------------------------------------
install -d -m 700 "$(dirname "$KUBECONFIG_PATH")"

# Re-point the server at the forwarded port and rename the guest's generic
# "default" entries to the context name, so a merge cannot clobber another
# cluster that also uses "default". The embedded certificates are untouched.
limactl shell "$VM_NAME" -- sudo cat /etc/rancher/k3s/k3s.yaml | sed \
  -e "s#https://127.0.0.1:$GUEST_PORT#https://127.0.0.1:$LOCAL_PORT#" \
  -e "s#^\( *\)name: default\$#\1name: $CONTEXT#" \
  -e "s#^\( *\)- name: default\$#\1- name: $CONTEXT#" \
  -e "s#^\( *\)cluster: default\$#\1cluster: $CONTEXT#" \
  -e "s#^\( *\)user: default\$#\1user: $CONTEXT#" \
  -e "s#^current-context: default\$#current-context: $CONTEXT#" \
  > "$KUBECONFIG_PATH"
chmod 600 "$KUBECONFIG_PATH"

# Merge into the main kubeconfig and select the new context. --flatten inlines any
# certificate file references so the result is self-contained.
#
# Delete the previous entries first. A merge never overwrites an existing context, so
# a recreated VM -- which has a new CA -- kept the stale certificate and every call
# failed with "certificate signed by unknown authority". Deleting the three entries by
# name makes this idempotent against a replaced cluster rather than only a fresh host.
kubectl config delete-context "$CONTEXT" >/dev/null 2>&1 || true
kubectl config delete-cluster "$CONTEXT" >/dev/null 2>&1 || true
kubectl config unset "users.$CONTEXT" >/dev/null 2>&1 || true

touch "$MAIN_KUBECONFIG"
chmod 600 "$MAIN_KUBECONFIG"
KUBECONFIG="$MAIN_KUBECONFIG:$KUBECONFIG_PATH" kubectl config view --flatten \
  > "$MAIN_KUBECONFIG.merged.$$"
mv "$MAIN_KUBECONFIG.merged.$$" "$MAIN_KUBECONFIG"
chmod 600 "$MAIN_KUBECONFIG"
kubectl config use-context "$CONTEXT" >/dev/null

echo "kubectl context '$CONTEXT' selected. Try: kubectl get pods -A"
