#!/usr/bin/env bash
# Apply the example Pod and enter it. A recipe a human runs by hand, not a cluster fact:
# attempt namespaces come from the Worker's fixed template (ADR-0028), so this lives in
# `examples/` rather than in the chart the platform applies.
#
# Usage:
#   ./start.sh                    # interactive pod, then a prepared shell
#   ./start.sh chat               # interactive pod, then Pi's TUI, ready to type
#   ./start.sh once               # one-shot run through the entrypoint, print logs
#   ./start.sh rpc                # interactive pod, then Pi RPC over stdin
#   ./start.sh delete             # remove the pod and both Secrets
#   CONTEXT=microk8s ./start.sh   # another cluster
set -euo pipefail

context="${CONTEXT:-docker-desktop}"
pod=agent-pi-dotnet
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mode="${1:-debug}"
shift || true

# The entrypoint creates the provider config in a 0700 temp directory and exports
# PI_CODING_AGENT_DIR for the process it starts. `kubectl exec` starts a new process from the
# pod spec, so that variable is absent there and `pi` reports "No models available". Discover
# the directory the entrypoint made and put the variable back before the shell runs.
kube() { kubectl --context "$context" "$@"; }

# Reuse a live pod instead of deleting it. Deleting one that a `kubectl exec` is attached to
# sends SIGTERM then SIGKILL, and the attached command exits 137 — which reads as an out-of-memory
# kill and is not one. Only a terminal pod (Completed, Error, gone) is replaced.
apply_interactive() {
    local phase
    phase="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    case "$phase" in
        Running|Pending)
            ;;
        *)
            kube delete pod "$pod" --ignore-not-found >/dev/null
            kube apply -f "$dir/pod.yaml" >/dev/null
            ;;
    esac
    kube wait --for=condition=Ready "pod/$pod" --timeout=180s >/dev/null
}

case "$mode" in
    debug)
        apply_interactive
        exec kubectl --context "$context" exec -it "$pod" -- bash -lc '
            agent_dir="$(ls -d /tmp/forge-fleet-pi-* 2>/dev/null | head -1)"
            if [ -n "$agent_dir" ]; then
                export PI_CODING_AGENT_DIR="$agent_dir"
            else
                echo "warning: no generated config directory found; pi will report no models" >&2
            fi
            echo "PI_CODING_AGENT_DIR=${PI_CODING_AGENT_DIR:-<unset>}"
            echo "try: pi --print \"Reply only: OK\""
            exec bash -i
        '
        ;;
    chat)
        # Pi's TUI needs a TTY and a TERM it can render under. `-it` supplies the TTY; kubectl sets
        # TERM=dumb when it has no local terminal to copy from, so a dumb value is replaced here.
        apply_interactive
        term="${TERM:-xterm-256color}"
        case "$term" in dumb) term=xterm-256color ;; esac
        exec kubectl --context "$context" exec -it "$pod" -- \
            env "TERM=$term" bash -lc '
                export PI_CODING_AGENT_DIR="$(ls -d /tmp/forge-fleet-pi-* | head -1)"
                cd /workspace
                exec pi --no-approve "$@"
            ' bash "$@"
        ;;
    rpc)
        apply_interactive
        exec kubectl --context "$context" exec -i "$pod" -- bash -lc '
            export PI_CODING_AGENT_DIR="$(ls -d /tmp/forge-fleet-pi-* | head -1)"
            exec pi --no-approve --mode rpc --no-session
        '
        ;;
    once)
        # `args` is the container command and it is the only difference, but a Pod cannot be
        # patched after creation — spec.containers[*].args is immutable. Render the one manifest
        # with the one-shot command instead, so there is still a single file to maintain.
        rendered="$(mktemp)"
        sed 's|^      args: .*$|      args: ["bash", "-lc", "id; dotnet --version; pi --print '"'"'Reply only: ONCE-OK'"'"'"]|' \
            "$dir/pod.yaml" > "$rendered"
        grep -q 'ONCE-OK' "$rendered" || { echo 'render failed: args line not found' >&2; exit 1; }
        kube delete pod "$pod" --ignore-not-found >/dev/null
        kube apply -f "$rendered" >/dev/null
        rm -f "$rendered"
        kube wait --for=jsonpath='{.status.phase}'=Succeeded "pod/$pod" --timeout=300s || true
        kube logs "$pod"
        ;;
    delete)
        kube delete pod "$pod" --ignore-not-found
        kube delete secret agent-git agent-github --ignore-not-found
        ;;
    *)
        echo "usage: $0 [chat|debug|once|rpc|delete]" >&2
        exit 2
        ;;
esac
