#!/usr/bin/env bash
# The one-command install of the cluster side of the vertical slice (issue #76; SPEC §20.1 AC-10).
#
# What runs where is the decision this script encodes: the trusted cloud half — PostgreSQL, the Control Plane with the
# console, and the LLM Gateway — stays on the developer's machine under `make dev-stack`, and only the cluster-side
# components go into Kubernetes: the platform foundation, the Worker and its cluster authority, and the egress proxy.
# Both halves meet over the Control Plane's URL and the database the Worker does not use, so nothing about the trust
# boundary depends on the database living in the cluster (SPEC §6.2, §13; docs/architecture/
# infrastructure-management.md §2).
#
# The charts for the host half exist and are kept for a future in-cluster install; this script does not install them.
# `charts/forgefleet-postgres` and the Control Plane and Gateway Deployments are deliberately not part of this path.
#
#   make dev-stack                     # the host half first; this script needs its URL and token
#   ./scripts/local/install.sh install # or: make install
#   ./scripts/local/install.sh status
#   ./scripts/local/install.sh uninstall
#
# Credentials come from `.dev/` (the dev stack's, gitignored) or are generated into `.dev/k8s/` on the first run. A
# second install of the same version converges and recreates nothing, because every release is an `upgrade --install`.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
prefix="${RELEASE_PREFIX:-forgefleet}"
core_namespace="${CORE_NAMESPACE:-forgefleet}"
platform_namespace="${PLATFORM_NAMESPACE:-platform}"
dev_dir="${FORGEFLEET_INSTALL_DIR:-$repo_root/.dev/k8s}"
dev_stack_dir="${FORGEFLEET_DEV_STACK_DIR:-$repo_root/.dev}"
worker_id="${WORKER_ID:-worker-local}"
timeout_seconds="${TIMEOUT_SECONDS:-300}"
# The Worker image. The default is a local build from this checkout, because a published tag does not exist until the
# image workflow has run on `main` and a clone must work before that (P1 on #128). Set WORKER_IMAGE to a published
# digest-pinned reference to skip the build.
worker_image="${WORKER_IMAGE:-forgefleet/worker:local}"
worker_image_built=0
# The agent image the Worker starts per attempt. Empty keeps the namespace-only mode; a value must be digest-pinned, and
# the chart refuses a tag-only one before the cluster sees it (SEC-08).
agent_image="${AGENT_IMAGE:-}"
worker_token_file="$dev_dir/worker-token"

release_foundation="$prefix"
release_worker="$prefix-worker"
release_egress="$prefix-egress"

log() { printf '%s\n' "$*"; }
fail() { printf 'error: %s\n' "$*" >&2; exit 1; }
require() { command -v "$1" >/dev/null 2>&1 || fail "'$1' is required but not on PATH."; }

rand_hex() { openssl rand -hex 32; }
rand_base64() { openssl rand -base64 32; }

# A dev stack's secret file carries a trailing newline; a token or DSN that keeps it is a credential that fails to
# authenticate with no visible difference. Every read of one goes through here.
read_secret() { tr -d '\r\n' <"$1"; }

# Whether the file's JWT is still valid. The token is a credential with an `exp`; a file that exists is not the same as a
# credential the Control Plane still accepts, and reusing an expired one makes a re-install report success while the
# Worker is refused. The `exp` claim is read without verifying the signature: this side only needs to know whether to mint
# a new one, and verification is the Control Plane's job (ADR-0003).
worker_token_valid() {
  [ -s "$worker_token_file" ] || return 1
  local payload claims expiry subject now
  payload=$(cut -d. -f2 "$worker_token_file" | tr '_-' '/+')
  case $(( ${#payload} % 4 )) in
    2) payload="$payload==" ;;
    3) payload="$payload=" ;;
  esac
  claims=$(printf '%s' "$payload" | openssl base64 -d -A 2>/dev/null)
  expiry=$(printf '%s' "$claims" | sed -n 's/.*"exp":\([0-9]*\).*/\1/p')
  subject=$(printf '%s' "$claims" | sed -n 's/.*"sub":"\([^"]*\)".*/\1/p')
  [ -n "$expiry" ] || return 1
  # The subject must be this Worker's id: the Control Plane refuses a token whose `sub` is another identity, so reusing
  # one after WORKER_ID changed would install a Worker that registers and is then rejected (ADR-0025).
  [ "$subject" = "$worker_id" ] || return 1
  now=$(date +%s)
  # A minute of margin: a token that expires while the install runs is a token that fails immediately after it.
  [ "$expiry" -gt "$((now + 60))" ]
}

ensure_worker_token() {
  mkdir -p "$dev_dir"
  chmod 700 "$dev_dir"
  if worker_token_valid; then
    return 0
  fi

  # Minted by the Control Plane binary's own `token` verb, never by a shell signer: the signing key, the audience, and the
  # capability vocabulary are the host's, so a second minter would drift from the bearer scheme that validates it. The
  # subject must equal WorkerId, or every call is refused as another identity (ADR-0003, ADR-0025).
  require dotnet
  local signing_key
  signing_key=$(read_secret "$dev_stack_dir/signing-key")

  env \
    ASPNETCORE_ENVIRONMENT=Development \
    "Authentication__Schemes__Bearer__SigningKeys__0__Issuer=dotnet-user-jwts" \
    "Authentication__Schemes__Bearer__SigningKeys__0__Value=$signing_key" \
    dotnet run --project "$repo_root/src/ForgeFleet.ControlPlane" --no-launch-profile -- \
    token --actor-id "$worker_id" \
    | grep -E '^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$' >"$worker_token_file"
  chmod 600 "$worker_token_file"
  [ -s "$worker_token_file" ] || fail "the Control Plane printed no token for '$worker_id' (see the output above)"
  log "worker token minted for '$worker_id'"
}

ensure_core_namespace() {
  kubectl create namespace "$core_namespace" --dry-run=client -o yaml | kubectl apply -f - >/dev/null
  log "namespace $core_namespace ready"
}

install_foundation() {
  # The foundation chart owns the platform namespaces and their Pod Security labels, so it goes first. Its release lives
  # in `default` because a release cannot be stored in a namespace the same chart creates: Helm refuses to adopt it.
  helm upgrade --install "$release_foundation" "$repo_root/charts/forgefleet" \
    --namespace default --wait --timeout "${timeout_seconds}s" >/dev/null
  log "platform foundation ready"
}

apply_worker_secret() {
  kubectl create secret generic "$release_worker" \
    --namespace "$platform_namespace" \
    --from-file=token="$worker_token_file" \
    --dry-run=client -o yaml | kubectl apply -f - >/dev/null
}

# Build the Worker image when the reference is the default local tag. Docker Desktop's Kubernetes cannot see the host's
# image store, so the build is loaded straight into the node's containerd — the same import the install used by hand.
build_worker_image() {
  case "$worker_image" in
    *@sha256:*|ghcr.io/*)
      return 0 ;;
  esac
  [ "${worker_image##*:}" = "local" ] || return 0
  [ "$worker_image_built" = "1" ] && return 0

  require docker
  # The token file's directory is where the temporary tarball goes, and `ensure_worker_token` has not run yet.
  mkdir -p "$dev_dir"
  docker buildx build --build-context repo="$repo_root" \
    --tag "$worker_image" --load "$repo_root/images/worker" >/dev/null \
    || fail "the Worker image did not build"
  # Docker Desktop cannot see the host image store, so the image is imported into the node's containerd. The node is the
  # container the kubelet runs in, which the caller may name; on a cluster whose nodes are not Docker containers the image
  # must come from a registry, and that is what WORKER_IMAGE (a digest) is for.
  local node="${KIND_NODE:-desktop-control-plane}"
  if docker inspect --type container "$node" >/dev/null 2>&1; then
    local tarball
    tarball=$(mktemp "${TMPDIR:-/tmp}/worker-image.XXXXXX.tar")
    docker save "$worker_image" -o "$tarball" \
      && docker exec -i "$node" ctr -n k8s.io images import - <"$tarball" >/dev/null \
      || fail "the Worker image could not be imported into $node"
    rm -f "$tarball"
  else
    # The default local tag exists only on this machine. A cluster whose nodes are not Docker containers cannot pull it,
    # so the install would report success while the Worker sits in ImagePullBackOff. Fail and say what to do.
    if [ "$worker_image" = "forgefleet/worker:local" ]; then
      fail "no local node container '$node' to import '$worker_image' into, and that tag exists only on this machine. Set WORKER_IMAGE to a published digest (for example ghcr.io/forge-fleet/forge-fleet/worker@sha256:...), or KIND_NODE to the node container name."
    fi
    log "no local node container '$node'; '$worker_image' must be pullable from the cluster"
  fi
  worker_image_built=1
  log "worker image built: $worker_image"
}

install_worker() {
  helm upgrade --install "$release_worker" "$repo_root/charts/forgefleet-worker" \
    --namespace "$platform_namespace" \
    --set "namespace=$platform_namespace" \
    --set-string "image.repository=${worker_image%:*}" \
    --set-string "image.tag=${worker_image##*:}" \
    --set "image.pullPolicy=IfNotPresent" \
    --set "controlPlane.baseUrl=$control_plane_url_in_cluster" \
    --set "controlPlanePolicy.offCluster.hostGatewayCIDR=$host_gateway_cidr" \
    --set "kubernetesApi.cidr=${api_endpoint%:*}/32" \
    --set "kubernetesApi.port=${api_endpoint##*:}" \
    ${agent_image:+--set-string workspace.agent.enabled=true --set-string workspace.agent.image=$agent_image} \
    --set "controlPlane.workerId=$worker_id" \
    --set "controlPlane.existingSecret=$release_worker" \
    --wait --timeout "${timeout_seconds}s" >/dev/null
  kubectl --namespace "$platform_namespace" rollout status "deployment/$release_worker" \
    --timeout="${timeout_seconds}s" >/dev/null
  log "worker ready (registered against $control_plane_url_in_cluster)"
}

install_egress() {
  # OPTIONAL and off by default here, because the pinned Squid build is OOM-killed by the kind node's cgroup accounting
  # on the local target (a known gap, #76). The chart is still what an install uses on a cluster where it runs; this flag
  # is what lets a developer prove the rest of the path without a proxy that cannot start.
  if [ "${INSTALL_EGRESS:-}" != "true" ]; then
    log "egress proxy skipped; set INSTALL_EGRESS=true on a cluster where its image starts"
    return 0
  fi

  helm upgrade --install "$release_egress" "$repo_root/charts/forgefleet-egress" \
    --namespace "$platform_namespace" \
    --set "namespace=$platform_namespace" \
    --wait --timeout "${timeout_seconds}s" >/dev/null
  log "egress proxy ready"
}

check_host_half() {
  [ -s "$dev_stack_dir/signing-key" ] || fail "no $dev_stack_dir/signing-key; run 'make dev-stack' first"
  curl -fsS --max-time 5 "$control_plane_url_local/healthz" >/dev/null 2>&1 \
    || fail "the Control Plane does not answer at $control_plane_url_local; run 'make dev-stack' first"
}

install() {
  require kubectl
  require helm
  require curl

  # Two addresses for one Control Plane, and they are not interchangeable: this script runs on the Mac, where the dev
  # stack listens on loopback, while the Worker runs in a pod, which reaches the Mac through Docker Desktop's
  # host gateway. A single value would be wrong in exactly one of the two places.
  control_plane_url_local="${CONTROL_PLANE_URL:-http://127.0.0.1:5031}"
  control_plane_url_in_cluster="${CONTROL_PLANE_URL_IN_CLUSTER:-http://host.docker.internal:5031}"
  # The address the Worker's NetworkPolicy names for the off-cluster Control Plane (SPEC §6.2). It must be the address a
  # pod resolves the host to, which is not the address the Mac uses: Docker Desktop's Kubernetes maps it to the gateway
  # of the VM's network. Resolved, not assumed, so a different Docker Desktop network is not silently blocked.
  if [ -n "${HOST_GATEWAY_CIDR:-}" ]; then
    host_gateway_cidr="$HOST_GATEWAY_CIDR"
  else
    local host_ip
    host_ip=$(kubectl run "host-probe-$RANDOM" --rm -i --restart=Never --image=postgres:18-alpine \
      --command -- getent hosts host.docker.internal 2>/dev/null | awk 'NR==1 {print $1}')
    [ -n "$host_ip" ] || fail "could not resolve host.docker.internal from a pod; set HOST_GATEWAY_CIDR to the host's address as the cluster sees it (the Worker's NetworkPolicy needs it)"
    host_gateway_cidr="$host_ip/32"
  fi
  # The API server as the kubelet sees it, not as a pod addresses it: kube-proxy DNATs the Service IP to this address and
  # port before NetworkPolicy matches, so a rule on the ClusterIP would admit nothing and the Worker's first namespace
  # read would hang. Read from the API's own Endpoints rather than guessed (SPEC §17 SEC-03).
  api_endpoint="${API_ENDPOINT:-$(kubectl -n default get endpoints kubernetes -o jsonpath='{.subsets[0].addresses[0].ip}:{.subsets[0].ports[0].port}' 2>/dev/null)}"
  [ -n "$api_endpoint" ] || fail "could not read the API server endpoint from the cluster"

  kubectl version >/dev/null 2>&1 || fail "kubectl cannot reach a cluster; set the context first"
  check_host_half

  ensure_core_namespace
  install_foundation
  build_worker_image
  ensure_worker_token
  apply_worker_secret
  install_worker
  install_egress

  printf '\n'
  log "The cluster side is installed. The trusted half runs on the host via 'make dev-stack':"
  log "  Control Plane + console  $control_plane_url_local (Worker reaches it at $control_plane_url_in_cluster)"
  log "  Worker                   $platform_namespace/$release_worker"
  log "  Worker token             $worker_token_file"
  log "  Agent image              ${agent_image:-none — namespaces only; set AGENT_IMAGE to start a runtime}"
  log ""
  log "  kubectl --namespace $platform_namespace get pods"
  log "  kubectl --namespace $platform_namespace logs deploy/$release_worker -f"
}

status() {
  kubectl --namespace "$platform_namespace" get pods
  helm list --all-namespaces 2>/dev/null || true
}

uninstall() {
  helm --namespace "$platform_namespace" uninstall "$release_egress" --ignore-not-found || true
  helm --namespace "$platform_namespace" uninstall "$release_worker" --ignore-not-found || true
  helm --namespace default uninstall "$release_foundation" --ignore-not-found || true
  log "releases uninstalled; the Worker token and the platform namespaces are kept"
}

case "${1:-}" in
  install) install ;;
  status) status ;;
  uninstall) uninstall ;;
  *) printf 'usage: %s install|status|uninstall\n' "$0" >&2; exit 2 ;;
esac
