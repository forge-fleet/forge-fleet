#!/usr/bin/env bash
# Entrypoint for the Forge Fleet Pi agent image.
#
# It does four things before the agent runs, and nothing that needs the Control Plane:
#   1. generates Pi's provider configuration from a provider key and base URL given as environment
#      variables, into a 0700 directory, as a 0600 file;
#   2. prepares the workspace checkout and the git identity;
#   3. authenticates git and gh for repository operations;
#   4. starts the command with project resources untrusted, then removes the generated config.
#
# The provider key is never baked into the image and is removed from the environment after it is
# written, so a command the model runs cannot read it from its inherited environment
# (SPEC §17 SEC-06, §15 LLM-01). The file remains readable by the agent process, which is the
# accepted residual risk that SPEC §18 records for credentials in the attempt.
#
# Configuration is read from these environment variables and from nothing else:
#
#   PI_API_KEY        provider key (required; a value like `ollama` for an unauthenticated server)
#   PI_BASE_URL       OpenAI-compatible base URL (default https://api.ollama.com/v1)
#   PI_MODEL          model id (default gpt-oss:20b)
#   PI_PROVIDER_ID    provider id used in models.json (default forge-fleet)
#   REPOSITORY_URL    repository to clone into WORKSPACE_DIR (optional)
#   REPOSITORY_BRANCH branch to clone (optional; the remote default when unset)
#   GITHUB_TOKEN      installation token for git and gh repository operations (optional)
#   GIT_AUTHOR_NAME   commit author name (optional)
#   GIT_AUTHOR_EMAIL  commit author email (optional)
#   WORKSPACE_DIR     workspace path (default /workspace)
#
# Usage: docker run --rm -it -e PI_API_KEY -e PI_BASE_URL ... forgefleet/agent-pi:latest pi

# shellcheck source=lib.sh
. /usr/local/bin/forge-fleet-lib.sh

workspace="${WORKSPACE_DIR:-/workspace}"
provider_id="${PI_PROVIDER_ID:-forge-fleet}"
base_url="${PI_BASE_URL:-https://api.ollama.com/v1}"
model="${PI_MODEL:-gpt-oss:20b}"

require_env PI_API_KEY

[ -d "$workspace" ] || mkdir -p "$workspace"

# 0700 directory under the container's temp filesystem: the agent directory holds the credential
# file, so it must not be traversable by another user and must not survive the container.
agent_dir="$(mktemp -d "${TMPDIR:-/tmp}/forge-fleet-pi-XXXXXX")"
chmod 700 "$agent_dir"

write_agent_config() {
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
        { "id": "${model}" }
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
    rm -rf "$agent_dir"
}

write_agent_config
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
