#!/usr/bin/env bash
# Shared helpers for the agent image's entrypoint. Sourced, never executed, so the Pi image and
# any future agent image prepare the workspace and the git identity the same way (SPEC §18.1).
#
# Everything here is idempotent: a restarted container must reuse a workspace that already holds
# uncommitted work rather than clone over it.

set -euo pipefail

log() {
    printf '[entrypoint] %s\n' "$*" >&2
}

die() {
    printf '[entrypoint] ERROR: %s\n' "$*" >&2
    exit 1
}

# require_env NAME... fails closed on a missing variable instead of starting a run that cannot
# reach the Control Plane or clone its repository. SPEC §19 LC-09: refuse, never idle.
require_env() {
    local name
    for name in "$@"; do
        if [ -z "${!name:-}" ]; then
            die "${name} is required and is not set"
        fi
    done
}

# clone_workspace URL BRANCH DIR clones once and reuses afterwards.
#
# A `.git` directory means a previous attempt already prepared the workspace. It may hold
# uncommitted changes, so it is reused and never re-cloned — that is the difference between a
# restart and data loss. A non-empty directory with no `.git` is refused rather than overwritten.
clone_workspace() {
    local url="$1" branch="${2:-}" dir="${3:-/workspace}"

    if [ -d "$dir/.git" ]; then
        log "workspace $dir already holds a checkout; reusing it"
        return 0
    fi

    if [ -n "$(ls -A "$dir" 2>/dev/null)" ]; then
        die "workspace $dir is not empty and is not a git checkout; refusing to overwrite it"
    fi

    # Shallow: an agent works on one branch of one repository, and a full history is both slower
    # and a larger write to the PVC on every attempt.
    local args=(clone --depth 1)
    if [ -n "$branch" ]; then
        args+=(--branch "$branch" --single-branch)
    fi

    log "cloning $url${branch:+ (branch $branch)} into $dir"
    if ! git "${args[@]}" "$url" "$dir"; then
        die "clone of $url failed"
    fi
}

# configure_git_identity sets the author a commit is attributed to (SPEC §18.1). Values come from
# configuration because an unattributed commit is not reviewable.
configure_git_identity() {
    local name="${GIT_AUTHOR_NAME:-}" email="${GIT_AUTHOR_EMAIL:-}"

    if [ -z "$name" ] || [ -z "$email" ]; then
        log "GIT_AUTHOR_NAME/GIT_AUTHOR_EMAIL are not set; git will refuse to commit until they are"
        return 0
    fi

    git config --global user.name "$name"
    git config --global user.email "$email"
    git config --global init.defaultBranch main
    log "git identity set to $name <$email>"
}

# configure_github_token points git and gh at a private repository without writing the token to
# a file that outlives the process.
#
# The credential is handed to git through an environment-injected credential helper, and to gh
# through GH_TOKEN. The token is not echoed: a `set -x` in a caller would otherwise put it in the
# build log.
configure_github_token() {
    local token="${GITHUB_TOKEN:-}"

    # Interactive authentication is off unless the operator asks for it.
    #
    # The default is fail-closed for SPEC §19 LC-09 ("refuse, never idle"): without a token,
    # `git push` blocks on a username prompt and `gh` starts the OAuth device flow, which prints a
    # code and waits for a human. An unattended agent then stalls, or asks an operator to authorize
    # a login it should never have requested.
    #
    # AGENT_ALLOW_INTERACTIVE_AUTH=1 is the explicit opt-out, for a local debugging session whose
    # point is to drive that login flow by hand. It is not a production setting: it lets a command
    # the model runs wait for input indefinitely.
    if [ "${AGENT_ALLOW_INTERACTIVE_AUTH:-0}" = "1" ]; then
        log "interactive auth allowed by AGENT_ALLOW_INTERACTIVE_AUTH=1; a command may wait for input"
    else
        export GIT_TERMINAL_PROMPT=0 \
            GCM_INTERACTIVE=never \
            GH_PROMPT_DISABLED=1
    fi

    if [ -z "$token" ]; then
        log "GITHUB_TOKEN is not set; git and gh will only reach public resources"
        return 0
    fi

    # A credential helper reading the environment beats a `.git-credentials` file: nothing on disk
    # contains the secret, and a reader of the filesystem finds nothing to copy.
    export GIT_CONFIG_COUNT=1 \
        GIT_CONFIG_KEY_0="credential.https://github.com.helper" \
        GIT_CONFIG_VALUE_0='!f() { echo "username=x-access-token"; echo "password=${GITHUB_TOKEN}"; }; f'
    export GH_TOKEN="$token"

    # gh keeps a config file; pin the host so it does not try to authenticate elsewhere.
    gh config set git_protocol https >/dev/null 2>&1 || true
    gh auth status >/dev/null 2>&1 \
        && log "gh authenticated from GITHUB_TOKEN" \
        || log "gh could not verify GITHUB_TOKEN; repository operations will fail closed"
}

# positive_int NAME VALUE fails closed on a value that is not a positive integer, and accepts empty.
# A malformed context window would otherwise reach models.json as a JSON syntax error Pi rejects at
# startup with a message naming the file rather than the variable.
positive_int() {
    local name="$1" value="${2:-}"
    [ -n "$value" ] || return 0
    case "$value" in
        ''|*[!0-9]*) die "${name} must be a positive integer, got '${value}'" ;;
        0) die "${name} must be greater than zero, got '${value}'" ;;
    esac
}

# scrub_secret_env removes provider and GitHub credentials from the process environment before the
# agent starts. Child processes inherit the environment, so a key left here is reachable from any
# command the model runs (SPEC §17 SEC-06). The values are already written where they are needed.
scrub_secret_env() {
    local name
    for name in "$@"; do
        unset "$name" || true
    done
}
