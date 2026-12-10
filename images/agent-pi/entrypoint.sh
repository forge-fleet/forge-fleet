#!/usr/bin/env bash
# Entrypoint for the Forge Fleet Pi agent image.
#
# It does four things before the agent runs, and nothing that needs the Control Plane:
#   1. settles where Pi's configuration comes from — supplied, or generated from the environment;
#   2. prepares the workspace checkout and the git identity;
#   3. authenticates git and gh for repository operations;
#   4. starts the command with project resources untrusted, then removes a generated config.
#
# The provider key is never baked into the image and is removed from the environment after it is
# written, so a command the model runs cannot read it from its inherited environment
# (SPEC §17 SEC-06, §15 LLM-01). The file remains readable by the agent process, which is the
# accepted residual risk that SPEC §18 records for credentials in the attempt.
#
# This script knows nothing about any provider: no endpoint, no model id, no vendor name. A value it
# invents would be wrong for the next operator and would make the image provider-specific.
#
# Configuration is read from these environment variables and from nothing else:
#
#   PI_API_KEY        provider key; required only when a config file must be generated
#   PI_BASE_URL       OpenAI-compatible base URL; required only when generating
#   PI_MODEL          model id; required only when generating
#   PI_CONTEXT_WINDOW context window in tokens for that model; optional. Unset means Pi's own
#                     default (128000), which is wrong for any model with a larger window
#   PI_MAX_OUTPUT_TOKENS
#                     maximum output tokens; optional. Unset means Pi's own default (16384)
#   PI_PROVIDER_ID    provider id written into models.json (default `forge-fleet`)
#   PI_CODING_AGENT_DIR
#                     a config directory to use instead of generating one (see "Config sources")
#   REPOSITORY_URL    repository to clone into WORKSPACE_DIR (optional)
#   REPOSITORY_BRANCH branch to clone (optional; the remote default when unset)
#   GITHUB_TOKEN      installation token for git and gh repository operations (optional)
#   GIT_AUTHOR_NAME   commit author name (optional)
#   GIT_AUTHOR_EMAIL  commit author email (optional)
#   WORKSPACE_DIR     workspace path (default /workspace)
#
# Config sources, in precedence order. The first one that applies wins:
#
#   1. PI_CODING_AGENT_DIR is set     — used as given. Nothing is generated, nothing is deleted.
#   2. ~/.pi/agent holds any file     — the same, at Pi's own default path, so a volume mounted
#                                       there is honoured without extra flags.
#   3. neither                        — models.json and settings.json are generated from
#                                       PI_API_KEY/PI_BASE_URL/PI_MODEL into a 0700 temp directory,
#                                       and that directory is removed on exit.
#
# In modes 1 and 2 the directory carries its own credential, so no environment key is read and none
# is required — requiring one there would be a fake check. `--no-approve` is added to the command
# line in every mode: it is a CLI override, so a supplied settings.json cannot make a cloned
# repository's .pi/extensions load.
#
# Usage, supplying the provider configuration as a mounted file — the supported way, because the
# image has no provider of its own:
#   docker run --rm -it -v ./pi-config:/home/agent/.pi/agent:ro -v "$PWD":/workspace agent-pi pi
#
# Or generating it from the environment, which is convenient for a one-off run:
#   docker run --rm -it -e PI_API_KEY -e PI_BASE_URL -e PI_MODEL ... agent-pi pi

# shellcheck source=lib.sh
. /usr/local/bin/forge-fleet-lib.sh

workspace="${WORKSPACE_DIR:-/workspace}"
provider_id="${PI_PROVIDER_ID:-forge-fleet}"

[ -d "$workspace" ] || mkdir -p "$workspace"

# Decide where Pi's configuration comes from before anything is written, so a supplied directory is
# never touched and a generated one is only removed if this script created it.
generated_dir=""
context_window=""
max_tokens=""

if [ -n "${PI_CODING_AGENT_DIR:-}" ]; then
    agent_dir="$PI_CODING_AGENT_DIR"
    [ -d "$agent_dir" ] || die "PI_CODING_AGENT_DIR=$agent_dir does not exist; create it or unset the variable"
    log "using supplied config directory $agent_dir"
elif [ -n "$(ls -A /home/agent/.pi/agent 2>/dev/null)" ]; then
    agent_dir=/home/agent/.pi/agent
    log "using mounted config directory $agent_dir"
else
    # 0700 directory under the container's temp filesystem: the agent directory holds the
    # credential file, so it must not be traversable by another user and must not survive the
    # container.
    agent_dir="$(mktemp -d "${TMPDIR:-/tmp}/forge-fleet-pi-XXXXXX")"
    chmod 700 "$agent_dir"
    generated_dir="$agent_dir"
    require_env PI_API_KEY PI_BASE_URL PI_MODEL
    base_url="$PI_BASE_URL"
    model="$PI_MODEL"

    # Pi's own defaults are 128000 context and 16384 output, which are safe only for a model that
    # actually has a 128k window. A larger window is not autodetected: neither the Gateway nor an
    # OpenAI-compatible endpoint returns one in a discovery call Pi could read, so it must be
    # declared. Left unset, Pi's defaults apply and nothing below is emitted — the image stays
    # provider-agnostic and does not invent a window for a model it has never seen.
    context_window="${PI_CONTEXT_WINDOW:-}"
    max_tokens="${PI_MAX_OUTPUT_TOKENS:-}"
    positive_int PI_CONTEXT_WINDOW "$context_window"
    positive_int PI_MAX_OUTPUT_TOKENS "$max_tokens"
fi

# A supplied directory belongs to whoever mounted it, so its permissions are reported rather than
# changed. A silently rewritten config is more surprising than a warning.
if [ -z "$generated_dir" ]; then
    # Only "no permission for group or other" matters; the owner bits are the mounter's choice.
    perm="$(stat -c '%a' "$agent_dir")"
    case "$perm" in
        *00) : ;;
        *) log "warning: $agent_dir is mode $perm; it holds a provider credential and should be 0700" ;;
    esac
fi

write_agent_config() {
    # The model entry carries only what was supplied. An unset key must be absent, not emitted as
    # null or 0: Pi reads `contextWindow` as a number and would take 0 as a real ceiling.
    local model_entry="\"id\": \"${model}\""
    if [ -n "$context_window" ]; then
        model_entry="${model_entry}, \"contextWindow\": ${context_window}"
    fi
    if [ -n "$max_tokens" ]; then
        model_entry="${model_entry}, \"maxTokens\": ${max_tokens}"
    fi

    # models.json declares one OpenAI-compatible provider, so the same configuration serves Ollama,
    # LM Studio, vLLM, or any other compatible endpoint without an image change.
    cat >"$agent_dir/models.json" <<JSON
{
  "\$schema": "https://pi.dev/schemas/models.schema.json",
  "providers": {
    "${provider_id}": {
      "baseUrl": "${base_url}",
      "api": "openai-completions",
      "apiKey": "${PI_API_KEY}",
      "models": [
        { ${model_entry} }
      ]
    }
  }
}
JSON

    # defaultProjectTrust=never, not "ask": a cloned repository may carry `.pi/extensions`, and
    # loading them would execute code the task author supplied. Print, JSON, and RPC modes cannot
    # show a trust prompt at all, so an unattended run must settle it here (issue #95, SPEC §17).
    cat >"$agent_dir/settings.json" <<JSON
{
  "\$schema": "https://pi.dev/schemas/settings.schema.json",
  "defaultProvider": "${provider_id}",
  "defaultModel": "${model}",
  "defaultProjectTrust": "never"
}
JSON

    chmod 600 "$agent_dir/models.json" "$agent_dir/settings.json"
}

cleanup() {
    # Only a directory this script generated is removed. A supplied one is someone's configuration
    # and outliving the container is the point of mounting it.
    if [ -n "$generated_dir" ]; then
        rm -rf "$generated_dir"
    fi
}

if [ -n "$generated_dir" ]; then
    write_agent_config
fi
export PI_CODING_AGENT_DIR="$agent_dir"

# The key is in models.json now. Anything else that reads OPENAI_API_KEY would pick the wrong
# value, and a child process inherits the environment, so remove both spellings.
scrub_secret_env PI_API_KEY OPENAI_API_KEY ANTHROPIC_API_KEY

configure_git_identity
configure_github_token

if [ -n "${REPOSITORY_URL:-}" ]; then
    clone_workspace "$REPOSITORY_URL" "${REPOSITORY_BRANCH:-}" "$workspace"
fi

cd "$workspace"

# An unattended run must also refuse project resources on the command line: the settings file is
# the default, and `--no-approve` is the explicit one-time decision that applies even when a
# repository ships its own `.pi` configuration. Flags are appended after the subcommand so a caller
# can still pass its own arguments.
if [ "${1:-}" = "pi" ]; then
    shift
    set -- pi --no-approve "$@"
fi

log "starting: $*"

# Run as a child rather than `exec` so the generated credential file is removed even when the agent
# exits normally. tini (PID 1) forwards signals here, and this forwards them to the child.
set +e
"$@" &
child=$!
trap 'kill -TERM "$child" 2>/dev/null' TERM INT
wait "$child"
status=$?
trap - TERM INT
set -e

cleanup
exit "$status"
