#!/usr/bin/env bash
# Development-only local stack: PostgreSQL, the Control Plane, the LLM Gateway, and the Console.
#
# This starts host processes, never an image, so a code change is picked up by `dotnet watch` (hot reload) and
# Vite (HMR) with no rebuild. Every listener is bound to 127.0.0.1. Credentials are generated into .dev/
# (gitignored) by the first `up` and are never in the repository.
#
# SPEC §13 puts the real topology in K3s; nothing here is a deployment. The decision is ADR-0046 and the guide is
# docs/dev-setup.md. The Make targets dev-stack, dev-stack-down, dev-stack-restart, dev-stack-status and
# dev-stack-reset call this script; users-list, users-create and users-delete call the Control Plane's `users` verb.
#
#   scripts/dev/stack.sh up|down|restart|status|reset

set -euo pipefail

# A failed CLI can write a core dump that holds the password and the signing key. This is a developer command, not a
# postmortem target, so a crash must not leave one behind. ADR-0047.
ulimit -c 0 2>/dev/null || true

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DEV_DIR="${FORGEFLEET_DEV_DIR:-$REPO_ROOT/.dev}"
LOG_DIR="$DEV_DIR/logs"
PID_DIR="$DEV_DIR/pids"
SIGNING_KEY_FILE="$DEV_DIR/signing-key"
# The connection string is built in postgres_connection(), after the generated password is known: the database now
# holds the console users, so its password is generated per stack, not a committed literal (ADR-0047).
GATEWAY_TOKEN_FILE="$DEV_DIR/gateway-token"
OPERATOR_PASSWORD_FILE="$DEV_DIR/operator-password"
PROVIDER_KEY_FILE="$DEV_DIR/provider-key"

# Every listener is loopback-only by default. A Worker running in a cluster reaches this stack through the host gateway,
# which needs a non-loopback bind; that is opt-in because it publishes the ports to the LAN, so an install that needs it
# sets STACK_BIND=0.0.0.0 and pairs it with the host firewall the local guide already requires. ADR-0046.
BIND="${STACK_BIND:-127.0.0.1}"
CONTROL_PLANE_PORT="${CONTROL_PLANE_PORT:-5031}"
GATEWAY_PORT="${GATEWAY_PORT:-5249}"
CONSOLE_PORT="${CONSOLE_PORT:-5173}"
POSTGRES_PORT="${POSTGRES_PORT:-54318}"
OPERATOR_USERNAME="${OPERATOR_USERNAME:-local-operator}"
OPERATOR_ACTOR_ID="${OPERATOR_ACTOR_ID:-local-operator}"
POSTGRES_PASSWORD_FILE="$DEV_DIR/postgres-password"

# The marker the shared settings loader reads: inside the stack the process environment is the only configuration
# source, so a stale appsettings.local.json cannot override what `up` set. ADR-0046.
STACK_MARKER="FORGEFLEET_DEV_STACK=1"

log() { printf '%s\n' "$*"; }
fail() { printf 'error: %s\n' "$*" >&2; exit 1; }

require() {
  command -v "$1" >/dev/null 2>&1 || fail "'$1' is required but not on PATH."
}

ensure_dirs() {
  mkdir -p "$LOG_DIR" "$PID_DIR"
  chmod 700 "$DEV_DIR"
}

rand_hex() { openssl rand -hex 32; }
rand_base64() { openssl rand -base64 32; }

# Generated once and kept, so a restart does not invalidate the console's users or rotate the Gateway credential.
# `reset` deletes them. Never tracked: .dev/ is gitignored.
ensure_secret() {
  local file=$1 generator=$2
  if [ ! -s "$file" ]; then
    "$generator" >"$file"
    chmod 600 "$file"
  fi
}

ensure_secrets() {
  ensure_secret "$SIGNING_KEY_FILE" rand_base64
  ensure_secret "$GATEWAY_TOKEN_FILE" rand_hex
  ensure_secret "$POSTGRES_PASSWORD_FILE" rand_hex
}

# The Control Plane's and the Gateway's connection string. Every caller goes through this, so the one place that
# knows the password is the one place that builds the DSN.
postgres_connection() {
  printf 'Host=127.0.0.1;Port=%s;Database=forgefleet;Username=forgefleet;Password=%s' \
    "$POSTGRES_PORT" "$(cat "$POSTGRES_PASSWORD_FILE")"
}

# docker compose reads this to create the container's role; it must be exported before the container first starts,
# or the role's password is the image default and the stack cannot connect.
export POSTGRES_PASSWORD="$(cat "$POSTGRES_PASSWORD_FILE" 2>/dev/null || true)"

pid_file() { printf '%s/%s.pid' "$PID_DIR" "$1"; }
log_file() { printf '%s/%s.log' "$LOG_DIR" "$1"; }

is_running() {
  local pid
  pid=$(cat "$(pid_file "$1")" 2>/dev/null || true)
  [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null
}

# Deepest-first descendants of a pid, so a child is signalled before its parent.
descendants() {
  local pid=$1 child
  for child in $(pgrep -P "$pid" 2>/dev/null || true); do
    descendants "$child"
  done
  printf '%s\n' "$pid"
}

# `dotnet watch` does not exit on SIGTERM and killing it alone orphans the app it launched, which then keeps the
# port bound and makes the next start fail with "address already in use". So the app is asked to stop first, and
# anything still alive afterwards — the watch parent always is — is killed outright.
stop_tree() {
  local root=$1 pids pid i alive
  pids=$(descendants "$root")

  for pid in $pids; do
    kill -TERM "$pid" 2>/dev/null || true
  done

  for i in $(seq 1 10); do
    alive=0
    for pid in $pids; do
      kill -0 "$pid" 2>/dev/null && alive=1
    done
    [ "$alive" -eq 0 ] && return 0
    sleep 1
  done

  for pid in $pids; do
    kill -KILL "$pid" 2>/dev/null || true
  done
}

start_process() {
  local name=$1
  shift
  if is_running "$name"; then
    log "$name already running (pid $(cat "$(pid_file "$name")"))."
    return 0
  fi

  local pid
  ( "$@" >>"$(log_file "$name")" 2>&1 & echo $! >"$(pid_file "$name")" )
  pid=$(cat "$(pid_file "$name")")
  log "started $name (pid $pid), log: $(log_file "$name")"
}

stop_process() {
  local name=$1 pid
  if ! is_running "$name"; then
    rm -f "$(pid_file "$name")"
    return 0
  fi
  pid=$(cat "$(pid_file "$name")")
  stop_tree "$pid"
  rm -f "$(pid_file "$name")"
  log "stopped $name"
}

http_ok() { curl -fsS --max-time 3 "$1" >/dev/null 2>&1; }

wait_for_http() {
  local name=$1 url=$2 seconds=${3:-120} i
  for i in $(seq 1 "$seconds"); do
    http_ok "$url" && return 0
    if ! is_running "$name"; then
      fail "$name exited during startup; see $(log_file "$name")"
    fi
    sleep 1
  done
  fail "$name did not answer $url within ${seconds}s; see $(log_file "$name")"
}

postgres_ready() {
  docker compose -f "$REPO_ROOT/docker-compose.yml" exec -T postgres \
    pg_isready -U forgefleet -d forgefleet >/dev/null 2>&1
}

# Console users are rows in the same PostgreSQL database login reads, and the Control Plane host owns both that table
# and the project row, so user management is that host's own `users` verb over the same connection string the host
# uses. No psql, no hand-signed token, no second credential writer. ADR-0030, ADR-0047.
# No --no-build: on a clean clone nothing has been built yet, and the first `users provision` runs before any
# `dotnet watch` has. `dotnet run` builds once and reuses the output; the incremental cost after that is small.
#
# The comment above is not inside the argument list. A `#` line inside a backslash continuation ends the command, so
# `env` ran with its assignments and no program, printed the whole environment, and `dotnet run` started without a
# connection string — the "ConnectionString property has not been initialized" this function used to fail with.
control_plane_cli() {
  env "$STACK_MARKER" \
    "ASPNETCORE_ENVIRONMENT=Development" \
    "ConnectionStrings__ControlPlane=$(postgres_connection)" \
    "Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning" \
    dotnet run --project "$REPO_ROOT/src/ForgeFleet.ControlPlane" --no-launch-profile -- "$@"
}

# The password the stack generated for its operator, so `up` can print it once. Kept in .dev/ like the other generated
# secrets rather than in the database, where it is only a hash.
# Reads the operator password, generating it when absent, and records in OPERATOR_PASSWORD_GENERATED whether it just
# wrote the file. Must be called directly, never inside `$(…)`: a command substitution runs in a subshell, so the flag
# it sets would be discarded and `up` would think a rotated password was an existing one.
OPERATOR_PASSWORD=""
OPERATOR_PASSWORD_GENERATED=0
load_operator_password() {
  if [ ! -s "$OPERATOR_PASSWORD_FILE" ]; then
    rand_hex >"$OPERATOR_PASSWORD_FILE"
    chmod 600 "$OPERATOR_PASSWORD_FILE"
    OPERATOR_PASSWORD_GENERATED=1
  fi
  OPERATOR_PASSWORD=$(cat "$OPERATOR_PASSWORD_FILE")
}

start_postgres() {
  require docker
  docker compose -f "$REPO_ROOT/docker-compose.yml" up -d
  local i
  for i in $(seq 1 60); do
    if postgres_ready; then
      # Postgres only applies POSTGRES_PASSWORD when it creates the data directory. A volume from before this stack
      # generated one still has the old role password, and then every CLI call fails to authenticate. Say so here, where
      # the fix is obvious, instead of leaving it to the first command that connects.
      #
      # The probe must reach the `host all all all scram-sha-256` line the entrypoint appends, or the password is never
      # checked. It cannot use the Unix socket (`local ... trust`) and it cannot use 127.0.0.1 either: initdb writes
      # `host all all 127.0.0.1/32 trust` before the appended line, and PostgreSQL uses the first match. The container's
      # own non-loopback address is the first source that line covers.
      if ! PGPASSWORD="$(cat "$POSTGRES_PASSWORD_FILE")" \
        docker compose -f "$REPO_ROOT/docker-compose.yml" exec -T -e PGPASSWORD postgres \
          sh -c 'exec psql -h "$(hostname -i | awk "{print \$1}")" -U forgefleet -d forgefleet -tAc "select 1"' \
          >/dev/null 2>&1; then
        fail "The PostgreSQL volume predates this stack's generated password; run 'make dev-stack-reset CONFIRM=yes'."
      fi
      log "postgres ready on 127.0.0.1:$POSTGRES_PORT"
      return 0
    fi
    sleep 1
  done
  fail "PostgreSQL did not become ready; see 'docker compose logs postgres'."
}

start_gateway() {
  local args=(
    env "$STACK_MARKER"
    "DOTNET_WATCH_SUPPRESS_EMOJIS=1"
    "ASPNETCORE_ENVIRONMENT=Development"
    "ASPNETCORE_URLS=http://$BIND:$GATEWAY_PORT"
    "ConnectionStrings__LlmGateway=$(postgres_connection)"
    "LlmGateway__OperatorToken=$(cat "$GATEWAY_TOKEN_FILE")"
  )
  # An upstream key is optional: without one the Gateway forwards nothing, and /healthz reports keyConfigured
  # false rather than the process refusing to start.
  if [ -s "$PROVIDER_KEY_FILE" ]; then
    args+=("LlmGateway__Provider__ApiKey=$(cat "$PROVIDER_KEY_FILE")")
  fi
  start_process gateway "${args[@]}" dotnet watch \
    --project "$REPO_ROOT/src/ForgeFleet.LlmGateway" --non-interactive --no-launch-profile run
  wait_for_http gateway "http://127.0.0.1:$GATEWAY_PORT/healthz"
}

start_control_plane() {
  start_process control-plane \
    env "$STACK_MARKER" \
    "DOTNET_WATCH_SUPPRESS_EMOJIS=1" \
    "ASPNETCORE_ENVIRONMENT=Development" \
    "ASPNETCORE_URLS=http://$BIND:$CONTROL_PLANE_PORT" \
    "ConnectionStrings__ControlPlane=$(postgres_connection)" \
    "Authentication__Schemes__Bearer__ValidIssuer=dotnet-user-jwts" \
    "Authentication__Schemes__Bearer__ValidAudiences__0=forgefleet-control-plane" \
    "Authentication__Schemes__Bearer__SigningKeys__0__Issuer=dotnet-user-jwts" \
    "Authentication__Schemes__Bearer__SigningKeys__0__Value=$(cat "$SIGNING_KEY_FILE")" \
    "ControlPlane__Auth__Enabled=true" \
    "LlmGateway__Enabled=true" \
    "LlmGateway__BaseUrl=http://127.0.0.1:$GATEWAY_PORT" \
    "LlmGateway__OperatorToken=$(cat "$GATEWAY_TOKEN_FILE")" \
    dotnet watch --project "$REPO_ROOT/src/ForgeFleet.ControlPlane" --non-interactive --no-launch-profile run
  wait_for_http control-plane "http://127.0.0.1:$CONTROL_PLANE_PORT/healthz"
}

start_console() {
  if [ ! -d "$REPO_ROOT/src/ForgeFleet.Console/node_modules" ]; then
    log "installing console dependencies (npm ci)…"
    ( cd "$REPO_ROOT/src/ForgeFleet.Console" && npm ci --no-audit --no-fund ) || fail "npm ci failed."
  fi
  start_process console \
    env "VITE_CONTROL_PLANE_URL=http://127.0.0.1:$CONTROL_PLANE_PORT" \
    npm --prefix "$REPO_ROOT/src/ForgeFleet.Console" run dev
  wait_for_http console "http://127.0.0.1:$CONSOLE_PORT/"
}

up() {
  require docker
  require dotnet
  require node
  require npm
  require openssl
  require curl
  require pgrep
  ensure_dirs
  ensure_secrets
  export POSTGRES_PASSWORD="$(cat "$POSTGRES_PASSWORD_FILE")"

  start_postgres

  # `provision` is idempotent and runs against the user table the host reads: it finds or creates the operator's
  # project and the user that names it, and never rotates an existing password. It also applies migrations, so the
  # first start does not have to boot the host before it can create anyone.
  local reset_flag=""
  load_operator_password
  if [ "$OPERATOR_PASSWORD_GENERATED" = "1" ]; then
    # A freshly generated file over a volume that may still hold the user: rotate it so the printed password is real.
    reset_flag="--reset-password"
  fi
  log "provisioning the console operator ${OPERATOR_USERNAME}"
  # The password is read from the file by the command, not passed on argv: /proc/<pid>/cmdline is readable by other
  # local users, and a 0600 file is not. ADR-0047.
  # shellcheck disable=SC2086 # An empty --reset-password must expand to nothing, not an empty argument.
  control_plane_cli users provision \
    --username "$OPERATOR_USERNAME" --actor-id "$OPERATOR_ACTOR_ID" \
    --password-file "$OPERATOR_PASSWORD_FILE" $reset_flag >/dev/null

  start_gateway
  start_control_plane
  start_console

  printf '\n'
  log "Local stack is up (Development only; every port on 127.0.0.1):"
  log "  Console       http://127.0.0.1:$CONSOLE_PORT"
  log "  Control Plane http://127.0.0.1:$CONTROL_PLANE_PORT"
  log "  LLM Gateway   http://127.0.0.1:$GATEWAY_PORT"
  log "  PostgreSQL    127.0.0.1:$POSTGRES_PORT"
  log ""
  log "Sign in at the console as ${OPERATOR_USERNAME} with password: ${OPERATOR_PASSWORD}"
  log ""
  log "Edit code and it reloads; no image is built. 'make dev-stack-status' reports each process,"
  log "'make dev-stack-down' stops them, and 'make dev-stack-reset' deletes this stack's data."
}

down() {
  stop_process console
  stop_process control-plane
  stop_process gateway
  # The database is left running: it is shared with a per-host run and the integration tests, and stopping it would
  # surprise a second terminal. `dev-stack-reset` is what removes it.
  log "stack stopped; PostgreSQL and its data volume are left running."
}

status_one() {
  local name=$1 purpose=$2 pid state
  if is_running "$name"; then
    pid=$(cat "$(pid_file "$name")")
    state="running (pid $pid)"
  else
    state="stopped"
  fi
  printf '%-15s %-38s %s\n' "$name" "$purpose" "$state"
}

container_state() {
  docker compose -f "$REPO_ROOT/docker-compose.yml" ps --format '{{.State}}' postgres 2>/dev/null | head -1
}

status() {
  # PostgreSQL is the one container; the other three are host processes with pid files.
  local postgres_state
  postgres_state=$(container_state)
  printf '%-15s %-38s %s\n' postgres "PostgreSQL  127.0.0.1:$POSTGRES_PORT" "${postgres_state:-not created}"
  status_one gateway "LLM Gateway http://127.0.0.1:$GATEWAY_PORT"
  status_one control-plane "Control Plane http://127.0.0.1:$CONTROL_PLANE_PORT"
  status_one console "Console     http://127.0.0.1:$CONSOLE_PORT"

  printf '\n'
  if postgres_ready; then log "postgres        healthy"; else log "postgres        not reachable"; fi
  if http_ok "http://127.0.0.1:$GATEWAY_PORT/healthz"; then log "gateway         healthy"; else log "gateway         no answer"; fi
  if http_ok "http://127.0.0.1:$CONTROL_PLANE_PORT/healthz"; then log "control-plane   healthy"; else log "control-plane   no answer"; fi
  if http_ok "http://127.0.0.1:$CONSOLE_PORT/"; then log "console         serving"; else log "console         no answer"; fi

  if postgres_ready; then
    printf '\n'
    control_plane_cli users list
  fi
}

reset() {
  log "This deletes this stack's state: the PostgreSQL volume (runs, grants, projects, users), the generated"
  log "signing key, the Gateway operator token, and the operator password."
  down
  docker compose -f "$REPO_ROOT/docker-compose.yml" down -v >/dev/null 2>&1 || true
  rm -rf "$DEV_DIR"
  log "reset complete; 'make dev-stack' starts a fresh stack."
}

restart() {
  down
  up
}

command=${1:-}
case "$command" in
  up) up ;;
  down) down ;;
  restart) restart ;;
  status) status ;;
  reset) reset ;;
  *)
    printf 'usage: %s up|down|restart|status|reset\n' "$0" >&2
    exit 2
    ;;
esac
