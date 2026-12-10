# Local execution cluster (Lima + K3s) for the Forge Fleet Worker.
# Declared here and in infrastructure/local/lima.yaml so the cluster is reproducible from Git.
# Targets cover only the local VM; bootstrap-level targets are described in
# docs/architecture/infrastructure-management.md §4 and are not implemented.

VM_NAME ?= forgefleet
VM_CONFIG ?= infrastructure/local/lima.yaml
LOCAL_PORT ?= 16443
K := limactl shell $(VM_NAME) sudo k3s kubectl

.PHONY: crds vm-create vm-start vm-stop vm-status vm-shell vm-delete \
        k8s-status k8s-pods k8s-events k8s-ready doctor \
        tunnel kubeconfig context kubectl egress egress-check lima-egress-check \
        egress-chart-check gateway-chart-check crds catalog-check crd-schema crd-schema-check \
        frontmatter-check agent-image-check supervisor-image-check pod-loopback-check

vm-create:
	limactl start --name=$(VM_NAME) $(VM_CONFIG)

# Install (or refresh) the `forgefleet` kubectl context and open the tunnel it
# needs. After this a bare `kubectl` targets the VM; no per-command KUBECONFIG.
# Safe to re-run; it does not disturb other contexts.
kubeconfig:
	./scripts/local/kubeconfig.sh

# Re-open only the SSH forward (127.0.0.1:LOCAL_PORT -> guest API). Use after a
# VM restart: the SSH port changes, so the old forward is dead but the installed
# kubeconfig still points at LOCAL_PORT and works again once this runs.
tunnel:
	./scripts/local/tunnel.sh

# Fail when the ruleset inlined in lima.yaml differs from forge-egress.nft. The
# provisioner cannot read a host path, so the file exists twice and this keeps the
# copies honest. `make lima-egress-fix` re-inlines.
lima-egress-check:
	./scripts/local/check-lima-egress.py

lima-egress-fix:
	./scripts/local/check-lima-egress.py --fix

# Re-apply the workload egress allowlist (SPEC 9.1) on a running VM. A fresh VM
# already has it from the provisioner; this is for an edit to the ruleset.
egress: kubeconfig
	./scripts/local/egress.sh

# Prove the allowlist discriminates: internet and LAN must time out, DNS must work.
egress-check:
	./scripts/local/egress-check.sh

# Render the egress proxy chart and assert its security properties, then boot the rendered
# base config to prove it denies with no compiled ACL. The same command CI runs, so a local
# pass means the egress-chart workflow passes. Needs helm and docker, no cluster.
egress-chart-check:
	./scripts/egress/verify-egress-chart.sh

# Render the LLM Gateway policy chart: assert ingress admits attempt namespaces and nothing else,
# and egress is DNS plus the provider the operator states (#88, SPEC §6.2). The negative controls in
# the script break each property and require it to fail. Needs helm, ruby, and python3; no cluster.
# The same command the gateway-chart workflow runs.
gateway-chart-check:
	./scripts/gateway/verify-gateway-chart.sh

# Validate the egress profile catalogue against its CRD schema, server-side. The
# CRD must be installed first: catalog-check installs it, then dry-runs every
# profile. Cheap enough to run before every commit that touches deploy/egress-profiles.
catalog-check: crds
	kubectl apply --dry-run=server -f deploy/crds/egressprofile.yaml
	kubectl apply --dry-run=server -f deploy/egress-profiles/

# Render the editor's JSON schema for EgressProfile from the CRD, so the two cannot
# drift. The YAML extension reads deploy/crds/egressprofile.schema.json; the CRD
# stays the source of truth and is what a cluster validates against.
crd-schema:
	./scripts/local/render-crd-schema.py

# Fail if the editor schema has fallen behind the CRD.
crd-schema-check:
	./scripts/local/render-crd-schema.py --check

# Build the Supervisor, the agent base, and both flavours, then assert their claims: pinned Pi version,
# non-root, no credential or provider reference (with a negative control), private or supplied config, an
# unwritable entrypoint, a workspace reused rather than re-cloned, and a Supervisor installed from its own
# image rather than compiled into an agent layer. Docker only; no registry.
agent-image-check:
	./scripts/m0/verify-agent-image.sh

# Prove the sidecar transport end to end: build the agent image, start its bridge, run a probe from a second
# container that shares the Pod's network namespace, and assert a container outside that namespace cannot reach
# it. Docker only; no registry, no cluster (ADR-0045).
pod-loopback-check:
	./examples/pod-loopback/start.sh

# Build the Supervisor image and assert its claims: non-root, no credential (with a negative control), the shipped
# settings select Pi, and a Control Plane it cannot reach makes it fail closed. Docker only; no registry.
supervisor-image-check:
	./scripts/m0/verify-supervisor-image.sh

# Parse every agent and skill frontmatter block. The same command runs in ci.yml before restore:
# an unquoted `: ` in a description is a YAML error that otherwise only shows up as a skill that
# does not load.
frontmatter-check:
	ruby scripts/ci/check-frontmatter.rb

# Install the Forge Fleet CRDs. The path is explicit: deploy/crds/ also holds the
# editor-only *.schema.json, which is not a Kubernetes object.
crds:
	kubectl apply -f deploy/crds/egressprofile.yaml

# Show or switch the active kubectl context.
context:
	kubectl config current-context

# kubectl against the VM regardless of the active context.
kubectl:
	kubectl --context forgefleet $(ARGS)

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
