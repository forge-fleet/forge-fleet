# Local execution cluster (Lima + K3s) for the Forge Fleet Worker.
# Declared here and in infrastructure/local/lima.yaml so the cluster is reproducible from Git.
# Targets cover only the local VM; bootstrap-level targets are described in
# docs/architecture/infrastructure-management.md §4 and are not implemented.

VM_NAME ?= forgefleet
VM_CONFIG ?= infrastructure/local/lima.yaml
K := limactl shell $(VM_NAME) sudo k3s kubectl

.PHONY: vm-create vm-start vm-stop vm-status vm-shell vm-delete \
        k8s-status k8s-pods k8s-events k8s-ready doctor

vm-create:
	limactl start --name=$(VM_NAME) $(VM_CONFIG)

vm-start:
	limactl start $(VM_NAME)

vm-stop:
	limactl stop $(VM_NAME)

vm-status:
	limactl list

vm-shell:
	limactl shell $(VM_NAME)

vm-delete:
	@test "$(CONFIRM)" = "yes" || (echo 'Destructive: use make vm-delete CONFIRM=yes'; exit 1)
	limactl delete $(VM_NAME)

k8s-status:
	$(K) get nodes -o wide

k8s-pods:
	$(K) get pods -A

k8s-events:
	$(K) get events -A --sort-by=.metadata.creationTimestamp

k8s-ready:
	$(K) wait --for=condition=Ready node --all --timeout=180s

doctor:
	limactl list
	limactl shell $(VM_NAME) uname -m
	limactl shell $(VM_NAME) df -h /
	limactl shell $(VM_NAME) free -h
	limactl shell $(VM_NAME) sudo systemctl is-active k3s
	$(K) get nodes -o wide
