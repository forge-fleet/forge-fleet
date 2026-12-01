#!/usr/bin/env bash
# Apply the workload egress allowlist to the Forge Fleet VM.
#
# The ruleset lives in infrastructure/local/forge-egress.nft, which is the single
# source of truth. This script copies it into the guest and loads it on the running
# VM, and is safe to re-run: `nft -f` replaces the table by name.
#
# Why not bake it into the Lima provision script? Lima provisions from the host but
# cannot read a host file into the guest, so inlining the ruleset there would mean a
# second copy that drifts. This runs after `make vm-create` (or `make k8s-ready`)
# instead, and `make egress` re-applies it after an edit.
#
# A dedicated systemd unit, `forge-egress.service`, loads the table after K3s on
# every boot. It is separate from `nftables.service` on purpose: that service loads
# /etc/nftables.conf, whose `flush ruleset` would delete kube-router's tables.
set -euo pipefail

VM_NAME="${VM_NAME:-forgefleet}"
HERE="$(cd "$(dirname "$0")" && pwd)"
RULESET="$HERE/../../infrastructure/local/forge-egress.nft"
GUEST_PATH="/etc/nftables.d/forge-egress.nft"

if [[ ! -f "$RULESET" ]]; then
  echo "missing ruleset: $RULESET" >&2
  exit 1
fi

if ! limactl shell "$VM_NAME" -- true 2>/dev/null; then
  echo "Lima instance '$VM_NAME' is not running. Run 'make vm-start'." >&2
  exit 1
fi

limactl shell "$VM_NAME" -- bash -lc "sudo install -d -m 0755 /etc/nftables.d && sudo install -m 0644 -T /dev/stdin $GUEST_PATH" \
  < "$RULESET"

# The unit is written by this script rather than shipped separately, so the file and
# the unit that loads it cannot disagree about the path.
limactl shell "$VM_NAME" -- bash -lc "sudo tee /etc/systemd/system/forge-egress.service >/dev/null" <<'UNIT'
[Unit]
Description=Forge Fleet workload egress allowlist (SPEC 9.1)
After=network-online.target k3s.service
Wants=network-online.target

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/sbin/nft -f /etc/nftables.d/forge-egress.nft
ExecReload=/usr/sbin/nft -f /etc/nftables.d/forge-egress.nft

[Install]
WantedBy=multi-user.target
UNIT

# `restart`, not `enable --now`: the unit is a oneshot with RemainAfterExit, so once
# active `--now` is a no-op and the table would stay as it was — which hides a
# deleted or edited table behind an "active" unit. A restart runs ExecStart again,
# and `nft -f` replaces the table by name so re-running does not stack duplicates.
limactl shell "$VM_NAME" -- bash -lc 'sudo systemctl daemon-reload && sudo systemctl enable forge-egress.service && sudo systemctl restart forge-egress.service' 

echo "Workload egress allowlist applied from infrastructure/local/forge-egress.nft"
