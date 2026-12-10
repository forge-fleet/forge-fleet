# Local execution cluster (Lima + K3s) for the Forge Fleet Worker.
# Declared here and in infrastructure/local/lima.yaml so the cluster is reproducible from Git.
# Targets cover only the local VM; bootstrap-level targets are described in
# docs/architecture/infrastructure-management.md §4 and are not implemented.

# make finds this file by walking up, so a target may be invoked from a subdirectory. Everything below is relative to
# the repository root, not to the caller's directory.
ROOT := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))

VM_NAME ?= forgefleet
VM_CONFIG ?= infrastructure/local/lima.yaml
LOCAL_PORT ?= 16443
K := limactl shell $(VM_NAME) sudo k3s kubectl

.PHONY: crds vm-create vm-start vm-stop vm-status vm-shell vm-delete \
        k8s-status k8s-pods k8s-events k8s-ready doctor \
        tunnel kubeconfig context kubectl egress egress-check lima-egress-check \
        egress-chart-check gateway-chart-check crds catalog-check crd-schema crd-schema-check \
        frontmatter-check agent-image-check supervisor-image-check pod-loopback-check \
        worker-image-check worker-rbac-check install install-status uninstall \
        dev-stack dev-stack-down dev-stack-restart dev-stack-status dev-stack-reset \
        users-list users-create users-provision users-delete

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

# Build the Worker image from the repository root, because its Dockerfile names a second build context (`repo=`) and its
# default context is images/worker (SPEC §6.1, #76). Docker only; no registry.
worker-image-check:
	docker buildx build --build-context repo=. --tag forgefleet/worker:local images/worker

# Render the Worker chart and compare its ClusterRole with the permissions the Worker proves at startup, then remove one
# verb from the rendered Role and require the comparison to fail. helm, ruby, and bash only; no cluster, no credential.
# ci.yml runs the same command in the required job.
worker-rbac-check:
	./scripts/worker/verify-worker-rbac.sh

# Install the cluster side on the current kubectl context: the platform foundation, the Worker with its ServiceAccount and
# RBAC, and the egress proxy only when INSTALL_EGRESS=true. PostgreSQL, the Control Plane and the LLM Gateway stay on the
# host under `make dev-stack`; see docs/guides/local-macos-k3s.md §10.1. The Worker token is minted into .dev/k8s
# (gitignored) and re-minted when it has expired. Re-running converges; nothing is recreated. Issue #76, SPEC §20.1 AC-10.
install:
	$(ROOT)/scripts/local/install.sh install

install-status:
	$(ROOT)/scripts/local/install.sh status

uninstall:
	$(ROOT)/scripts/local/install.sh uninstall

# The trusted components on a developer's machine: PostgreSQL in compose, and the Control Plane, LLM Gateway, and
# Console as host processes under `dotnet watch` / Vite, so a code change reloads with no image build. Every port is
# bound to 127.0.0.1 and every credential is generated into .dev/ (gitignored) on the first start. Development only;
# the real topology is K3s (SPEC §13). ADR-0046, docs/dev-setup.md.
dev-stack:
	$(ROOT)/scripts/dev/stack.sh up

dev-stack-down:
	$(ROOT)/scripts/dev/stack.sh down

dev-stack-restart:
	$(ROOT)/scripts/dev/stack.sh restart

dev-stack-status:
	$(ROOT)/scripts/dev/stack.sh status

# Destructive: stops the stack and deletes the PostgreSQL volume (runs, grants, projects, users), the signing key, the
# Gateway operator token, and the operator password. `make dev-stack` then starts a fresh stack. CONFIRM=yes is
# required, as for `vm-delete`: a mistyped target name should not drop a database.
dev-stack-reset:
	@test "$(CONFIRM)" = "yes" || (echo 'Destructive: use make dev-stack-reset CONFIRM=yes'; exit 1)
	$(ROOT)/scripts/dev/stack.sh reset

# Console users, which are rows in the same PostgreSQL database the Control Plane reads at login, created and deleted
# through the Control Plane's own `users` verb over the same connection string the host reads. ADR-0047.
#
# A user names an actor and a project, and the command proves the actor owns the project — the same check every
# project-scoped request makes. `users-provision` is the path that creates both, so `make users-create USERNAME=alice`
# on its own is for a second operator inside a project that already exists; give ACTOR_ID and PROJECT_ID for that.
#
# The database password is the stack's generated file. There is no fallback to a literal when the file exists but
# cannot be read: a silent fallback would try a known default against a database that rejected it.
DEV_PASSWORD_FILE ?= $(ROOT)/.dev/postgres-password
# The documented default when no stack has run: the throwaway password a bare `docker compose up -d` uses.
DEV_PASSWORD ?= $(if $(wildcard $(DEV_PASSWORD_FILE)),$(shell cat $(DEV_PASSWORD_FILE)),forgefleet)
DEV_CONNECTION ?= Host=127.0.0.1;Port=54318;Database=forgefleet;Username=forgefleet;Password=$(DEV_PASSWORD)
# FORGEFLEET_DEV_STACK=1 is what the host's settings loader reads to skip appsettings.local.json. Without it, a
# developer's per-host file wins over DEV_CONNECTION and `make users-provision` writes a user into a different database
# than the stack reads — which reopens the known-credential path this branch closes. The stack script exports the same
# marker for its own CLI calls. ADR-0046, ADR-0047.
DEV_ENV := env FORGEFLEET_DEV_STACK=1 DOTNET_ENVIRONMENT=Development ConnectionStrings__ControlPlane="$(DEV_CONNECTION)" "Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning"
# --no-launch-profile: the command needs no launch profile, and `dotnet run` otherwise prints "Using launch settings
# from …" before the table.
DEV_USERS := $(DEV_ENV) dotnet run --project $(ROOT)/src/ForgeFleet.ControlPlane --no-launch-profile -- users

# @-prefixed lines keep make from echoing the long command line; only the command's output is worth reading.
users-list:
	@$(DEV_USERS) list

# ACTOR_ID defaults to USERNAME; PROJECT_ID defaults to 1. Both must describe a project the actor owns.
# PASSWORD_FILE keeps the password off the command line; PASSWORD= is the shortcut that does not.
users-create:
	@test -n "$(USERNAME)" || (echo 'Usage: make users-create USERNAME=<name> [ACTOR_ID=<actor>] [PROJECT_ID=<id>] [PASSWORD=<pw> | PASSWORD_FILE=<path>] [CAPABILITIES="steer tasks"]'; exit 1)
	@$(DEV_USERS) create --username "$(USERNAME)" $(if $(ACTOR_ID),--actor-id "$(ACTOR_ID)",) $(if $(PROJECT_ID),--project-id "$(PROJECT_ID)",) $(if $(PASSWORD_FILE),--password-file "$(PASSWORD_FILE)",) $(if $(PASSWORD),--password "$(PASSWORD)",) $(if $(CAPABILITIES),--capability "$(CAPABILITIES)",)

# The first-run path: find or create the actor's project and the user that names it. Idempotent, and it never rotates
# an existing password unless RESET_PASSWORD=1.
users-provision:
	@test -n "$(USERNAME)" || (echo 'Usage: make users-provision USERNAME=<name> [ACTOR_ID=<actor>] [PASSWORD_FILE=<path>]'; exit 1)
	@$(DEV_USERS) provision --username "$(USERNAME)" $(if $(ACTOR_ID),--actor-id "$(ACTOR_ID)",) $(if $(PASSWORD_FILE),--password-file "$(PASSWORD_FILE)",) $(if $(RESET_PASSWORD),--reset-password,)

users-delete:
	@test -n "$(USERNAME)" || (echo 'Usage: make users-delete USERNAME=<name>'; exit 1)
	@$(DEV_USERS) delete --username "$(USERNAME)"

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
