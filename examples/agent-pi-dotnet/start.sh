#!/usr/bin/env bash
# Apply the example Pod and enter it. A recipe a human runs by hand, not a cluster fact:
# attempt namespaces come from the Worker's fixed template (ADR-0028), so this lives in
# `examples/` rather than in the chart the platform applies.
#
# Usage:
#   ./start.sh                    # interactive pod, then a prepared shell
#   ./start.sh chat               # interactive pod, then Pi's TUI, ready to type
#   ./start.sh once               # one-shot run, print logs, delete the Pod (KEEP=1 to inspect)
#   ./start.sh rpc                # interactive pod, then Pi RPC over stdin
#   ./start.sh list               # pods this example owns, with their phase
#   ./start.sh delete [all]       # remove the pod (or every instance) and the Secrets
#
# Run more than one agent at once by naming the instance:
#   INSTANCE=1 ./start.sh chat    # pod agent-pi-dotnet-1
#   INSTANCE=2 ./start.sh chat    # pod agent-pi-dotnet-2, same Secrets
#   ./start.sh delete all         # all instances and both Secrets
#
# CONTEXT=microk8s ./start.sh     # another cluster
set -euo pipefail

context="${CONTEXT:-docker-desktop}"
base_pod=agent-pi-dotnet
instance="${INSTANCE:-}"
label="app.kubernetes.io/name=agent-pi-dotnet-example"
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
mode="${1:-debug}"
shift || true

# allocate_instance picks the next free id by looking at what already exists. `chat` and the other
# interactive modes call this when INSTANCE is unset: sharing one Pod between terminals shares one
# container, one /workspace, and one Pi session directory, so three terminals became three `pi`
# processes editing the same checkout. An explicit INSTANCE still wins, for resuming a session.
allocate_instance() {
    local used max=0 name n
    used="$(kubectl --context "$context" get pods -o name 2>/dev/null | sed 's|^pod/||' || true)"
    for name in $used; do
        case "$name" in
            "$base_pod") n=0 ;;
            "$base_pod"-*) n="${name#"$base_pod"-}"; [[ "$n" =~ ^[0-9]+$ ]] || continue ;;
            *) continue ;;
        esac
        # `if`, not `(( … )) && …`: a false arithmetic test returns 1, and under `set -e` that
        # can end the script instead of just skipping the assignment.
        if (( n > max )); then
            max="$n"
        fi
    done
    echo $(( max + 1 ))
}

if [[ -z "$instance" ]]; then
    case "$mode" in
        debug|chat|rpc) instance="$(allocate_instance)" ;;
    esac
fi

if [[ -n "$instance" ]]; then
    # No dot in a Pod name, and DNS-1123 caps it at 63 characters.
    if [[ ! "$instance" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ ]]; then
        echo "INSTANCE must be lowercase letters, digits, or '-': got '$instance'" >&2
        exit 2
    fi
    pod="$base_pod-$instance"
else
    pod="$base_pod"
fi

# The entrypoint creates the provider config in a 0700 temp directory and exports
# PI_CODING_AGENT_DIR for the process it starts. `kubectl exec` starts a new process from the
# pod spec, so that variable is absent there and `pi` reports "No models available". Discover
# the directory the entrypoint made and put the variable back before the shell runs.
kube() { kubectl --context "$context" "$@"; }

# prepare_agent_env: the entrypoint exports PI_CODING_AGENT_DIR, GH_TOKEN, and the git credential
# helper variables for the process it starts. `kubectl exec` starts a NEW process from the pod spec,
# so none of that is inherited: `pi` reports no models, `gh auth status` says not logged in, and a
# push fails with "could not read Username" even though the entrypoint printed
# "gh authenticated from GITHUB_TOKEN". Put the same environment back before the shell runs.
# The credential helper reads $GITHUB_TOKEN at call time, so only the variables are restored —
# the secret itself is already in the container environment from the Secret.
prepare_agent_env='
    agent_dir="$(ls -d /tmp/forge-fleet-pi-* 2>/dev/null | head -1)"
    if [ -n "$agent_dir" ]; then
        export PI_CODING_AGENT_DIR="$agent_dir"
    else
        echo "warning: no generated config directory found; pi will report no models" >&2
    fi
    if [ -n "${GITHUB_TOKEN:-}" ]; then
        export GH_TOKEN="$GITHUB_TOKEN"
        export GIT_CONFIG_COUNT=1
        export GIT_CONFIG_KEY_0="credential.https://github.com.helper"
        export GIT_CONFIG_VALUE_0='"'"'!f() { echo "username=x-access-token"; echo "password=${GITHUB_TOKEN}"; }; f'"'"'
        export GIT_TERMINAL_PROMPT=0 GH_PROMPT_DISABLED=1
    fi
' 

# render_pod FILE [sed-expression]: write the manifest with this instance's name, and optionally
# with the command replaced. A Pod cannot be patched after creation — spec.containers[*].args is
# immutable — so the one-shot command is rendered into a temp file rather than kept as a second
# manifest that would drift.
render_pod() {
    local out="$1" extra="${2:-}"
    sed -e "s|^  name: $base_pod\$|  name: $pod|" "$dir/pod.yaml" >"$out"
    if [[ -n "$extra" ]]; then
        sed -i.bak -e "$extra" "$out" && rm -f "$out.bak"
    fi
    if ! grep -qx "  name: $pod" "$out"; then
        echo "render failed: pod name not replaced in $out" >&2
        exit 1
    fi
}

apply_interactive() {
    local phase
    phase="$(kube get pod "$pod" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    case "$phase" in
        Running|Pending)
            kube label pod "$pod" "$label" --overwrite >/dev/null 2>&1 || true
            ;;
        *)
            kube delete pod "$pod" --ignore-not-found >/dev/null
            local rendered
            rendered="$(mktemp)"
            render_pod "$rendered"
            kube apply -f "$rendered" >/dev/null
            rm -f "$rendered"
            ;;
    esac
    kube wait --for=condition=Ready "pod/$pod" --timeout=180s >/dev/null
}

case "$mode" in
    debug)
        apply_interactive
        exec kubectl --context "$context" exec -it "$pod" -- \
            env "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                echo "PI_CODING_AGENT_DIR=${PI_CODING_AGENT_DIR:-<unset>}"
                echo "gh: $(gh auth status 2>&1 | grep -m1 -i "logged in" || echo "not logged in")"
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
            env "TERM=$term" "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                cd /workspace
                exec pi --no-approve "$@"
            ' bash "$@"
        ;;
    rpc)
        apply_interactive
        exec kubectl --context "$context" exec -i "$pod" -- \
            env "FORGE_FLEET_PREAMBLE=$prepare_agent_env" bash -lc '
                eval "$FORGE_FLEET_PREAMBLE"
                exec pi --no-approve --mode rpc --no-session
            '
        ;;
    once)
        rendered="$(mktemp)"
        render_pod "$rendered" \
            's|^      args: .*$|      args: ["bash", "-lc", "id; dotnet --version; pi --print '"'"'Reply only: ONCE-OK'"'"'"]|'
        grep -q 'ONCE-OK' "$rendered" || { echo 'render failed: args line not found' >&2; exit 1; }
        kube delete pod "$pod" --ignore-not-found >/dev/null
        kube apply -f "$rendered" >/dev/null
        rm -f "$rendered"
        kube wait --for=jsonpath='{.status.phase}'=Succeeded "pod/$pod" --timeout=300s || true
        kube logs "$pod"
        # A bare Pod has no garbage collector: unlike a Job, it keeps its terminal phase forever
        # until something deletes it. Remove it once the logs are read, unless KEEP=1 asks to
        # inspect the filesystem afterwards.
        if [[ "${KEEP:-}" == "1" ]]; then
            echo "keeping pod/$pod (KEEP=1): kubectl --context $context exec -it $pod -- bash"
        else
            kube delete pod "$pod" --ignore-not-found >/dev/null
        fi
        ;;
    list)
        kube get pods -l "$label" -o custom-columns='NAME:.metadata.name,PHASE:.status.phase,AGE:.metadata.creationTimestamp' || true
        ;;
    delete)
        if [[ "${1:-}" == "all" ]]; then
            kube delete pods -l "$label" --ignore-not-found
            kube delete secret agent-git agent-github --ignore-not-found
        elif [[ -n "${INSTANCE:-}" ]]; then
            kube delete pod "$pod" --ignore-not-found
            # The Secrets are shared by every instance, so they go only when nothing is left.
            if [[ -z "$(kube get pods -l "$label" -o name 2>/dev/null)" ]]; then
                kube delete secret agent-git agent-github --ignore-not-found
            fi
        else
            # Refuse rather than guess. `delete` used to target the base Pod, which is now one of
            # several, so a bare `delete` could remove the session another terminal is using.
            echo "which one? pass INSTANCE=<id> or 'delete all'." >&2
            kube get pods -l "$label" -o custom-columns='NAME:.metadata.name,PHASE:.status.phase' >&2 || true
            exit 2
        fi
        ;;
    *)
        echo "usage: [INSTANCE=<id>] $0 [chat|debug|once|rpc|list|delete [all]]" >&2
        exit 2
        ;;
esac
