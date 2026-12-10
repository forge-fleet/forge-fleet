#!/usr/bin/env bash
# Prove the Supervisor's route to Pi: the bridge in the agent container listens on the Pod's loopback, starts Pi as its
# child, and carries the adapter's JSONL records to a second container that shares the network namespace. That is the
# sidecar shape ADR-0045 chose, reproduced with Docker so it needs no cluster and no scheduler.
#
# Usage:
#   ./start.sh            build the agent image, start the bridge, run the probe, print the transcript
#   ./start.sh build      build the agent image from this tree
#   ./start.sh probe      run the probe against a bridge that is already running
#   ./start.sh negative   assert a container outside the Pod's network namespace cannot reach the bridge
#   ./start.sh check      render and lint the Kubernetes manifest, without a cluster
#   ./start.sh logs       the agent container's log
#   ./start.sh delete     remove the agent container
#
# Why Docker rather than a Pod: a container run with `--network container:<name>` shares the network namespace of
# another, which is exactly what two containers in one Pod do. A local image is then usable without a registry, and the
# reachability assertion is real rather than mocked. The Kubernetes Job is #74's scope; this recipe is the transport.
#
# The bridge listens on 127.0.0.1 inside that namespace. A container started normally gets its own namespace and cannot
# reach it, which `negative` asserts.
set -euo pipefail

dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$dir/../.." && pwd)"
image=forgefleet/agent-pi:local
agent=forge-fleet-bridge-example
port="${BRIDGE_PORT:-43124}"
mode="${1:-up}"
state="${STATE_DIR:-$repo_root/artifacts/pod-loopback-agent}"

build() {
    echo "== building $image"
    docker build -t "$image" "$repo_root/images/agent-pi"
}

start_bridge() {
    docker rm -f "$agent" >/dev/null 2>&1 || true
    # The attempt state the Supervisor writes is on a volume both containers mount. Here that volume is a host directory
    # bind-mounted at the same path in the bridge container, so the path the probe names resolves to the file the
    # Supervisor wrote — the same contract the Pod's two mounts give. ADR-0045.
    rm -rf "$state" && mkdir -m 0700 "$state"
    # The bridge entrypoint bypasses the image's default entrypoint: that one prepares Pi for a model call, and this
    # recipe proves the transport, not the model. The bridge starts Pi itself, so it must be the container's process.
    docker run -d --name "$agent" \
        -e "FORGEFLEET_BRIDGE_PORT=$port" \
        -e FORGEFLEET_BRIDGE_SHUTDOWN_GRACE_MS=1000 \
        -v "$state:/var/run/forge-fleet/agent" \
        --entrypoint /usr/local/bin/forge-fleet-agent \
        "$image" bridge >/dev/null

    for _ in $(seq 1 60); do
        if docker logs "$agent" 2>&1 | grep -q "listening on 127.0.0.1:$port"; then
            return 0
        fi
        sleep 0.2
    done
    echo "the bridge did not begin listening; log follows" >&2
    docker logs "$agent" >&2 || true
    return 1
}

probe() {
    # The volume the Supervisor writes and Pi reads is a host directory here, mounted into the bridge container at the
    # agent's path. The probe writes a minimal models.json into it *from its own container* and names that same path in
    # the frame, so Pi reading it proves the path crosses the container boundary rather than resolving inside one
    # container. uid 10001 must be able to write it: the directory is created 0777 with the file 0644, both thrown away
    # by `delete`, because a credential-free probe config is the only thing it holds and it never leaves the host.
    # Never remove "$state" here: the bridge container already bind-mounted it, and recreating the directory would leave
    # the mount pointing at a deleted inode. Only create what is missing beneath it.
    mkdir -p "$state/probe-agent" && chmod -R 0777 "$state"
    cat > "$state/probe-agent/models.json" <<'JSON'
{"providers":{"probe":{"baseUrl":"http://127.0.0.1:9/v1","api":"openai-completions","apiKey":"no-provider","models":[{"id":"probe"}]}}}
JSON
    chmod -R 0777 "$state/probe-agent"

    # A second container in the same network namespace and with the same volume mounted at the same path. It sends the
    # start frame the adapter sends and reads the reply the real `pi` in the image produces, so a pass means the bridge
    # started Pi, Pi read the config the probe wrote across the boundary, and its records came back.
    docker run --rm --network "container:$agent" \
        -v "$dir/probe.mjs:/probe.mjs:ro" \
        -v "$state:/var/run/forge-fleet/agent" \
        -e PROBE_AGENT_DIR=/var/run/forge-fleet/agent/probe-agent \
        --entrypoint node "$image" /probe.mjs "http://127.0.0.1:$port"
}

negative() {
    # A container with its own network namespace is what any Pod other than this one looks like, and a wildcard bind
    # would answer on its own eth0 address. Probing 127.0.0.1 there proves only that loopback is per-namespace: it
    # refuses for a 0.0.0.0 bind too. So this dials the bridge container's routable address instead, which is reachable
    # only if the listener is not loopback-bound. ADR-0045.
    local address
    address="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$agent" 2>/dev/null)"
    if [[ -z "$address" ]]; then
        echo "could not read the bridge container's address" >&2
        return 1
    fi

    docker run --rm --entrypoint node "$image" -e "
        const net = require('node:net');
        const socket = net.connect($port, '$address');
        socket.on('connect', () => { console.log('REACHABLE on $address'); socket.destroy(); process.exit(1); });
        socket.on('error', (error) => { console.log('unreachable on $address: ' + error.code); process.exit(0); });
    "
}

case "$mode" in
    build)
        build
        ;;
    probe)
        probe
        ;;
    negative)
        negative
        ;;
    check)
        # The Kubernetes shape and the Docker recipe describe the same two containers. A client-side dry run is what can
        # run without a scheduler and without images the cluster can pull, so it stays useful on any machine. A cluster
        # whose kubelet shares this Docker's image store can apply pod.yaml as-is.
        kubectl apply --dry-run=client -f "$dir/pod.yaml" >/dev/null
        echo "pod.yaml is valid; applying it needs a cluster that can pull $image and forgefleet/supervisor:local"
        ;;
    logs)
        docker logs "$agent"
        ;;
    delete)
        docker rm -f "$agent" >/dev/null
        rm -rf "$state"
        ;;
    up)
        build
        start_bridge
        probe
        echo
        negative
        echo
        echo "The bridge carried a JSONL exchange between a second container and Pi over the Pod loopback,"
        echo "and a container outside that namespace could not reach it."
        echo "Inspect with: $0 logs     Remove with: $0 delete"
        ;;
    *)
        echo "usage: $0 [build|probe|negative|check|logs|delete]" >&2
        exit 2
        ;;
esac
