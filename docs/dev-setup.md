# Local development setup

## Prerequisites

- .NET SDK 11.0.100 or later feature band (`global.json` pins the floor and rolls
  forward within the feature band).
- Docker, for PostgreSQL 18 and the integration tests.

- Node and npm, for the operator console.

K3s is not required for the current skeleton or the M0 PoC. The PoC's image and sandbox checks
need only Docker; see [M0 PoC checks](#m0-poc-checks).

## Local stack

One command starts the trusted four — PostgreSQL, the Control Plane, the LLM Gateway, and the Console — as a
development loop, and one stops or reports them:

```bash
make dev-stack           # start; prints the console URL and the operator's sign-in
make dev-stack-status    # each process, and whether it answers
make dev-stack-restart   # stop and start; state survives (see below)
make dev-stack-down      # stop the three hosts; PostgreSQL is left running
make dev-stack-reset CONFIRM=yes   # destructive: stop and delete the volume and .dev/
```

Every port is bound to `127.0.0.1`: Control Plane `5031`, LLM Gateway `5249`, Console `5173`, PostgreSQL `54318`.
The .NET hosts run under `dotnet watch` and the Console under Vite, so editing a file reloads it and no image is
built. The decision and its rejected alternatives are [ADR-0046](adr/0046-local-dev-stack.md).

### First run

The first `make dev-stack` generates its secrets into `.dev/` (gitignored, mode `0600`) and provisions the console
operator:

- `.dev/signing-key` and `.dev/gateway-token`, the Development signing key and the Gateway's operator credential;
- `.dev/operator-password`, the operator's password, generated once and kept across restarts;
- the operator itself, a row in `control_plane.users`, created through ASP.NET Core Identity's `UserManager`, and
  the project it owns.

An upstream provider key is optional and not generated: without one the Gateway starts and forwards nothing, and
`/healthz` reports `keyConfigured: false`. Put `PI_API_KEY` in `.dev/provider-key` before `make dev-stack` to exercise
a real model call.

Open `http://127.0.0.1:5173` and sign in with `local-operator` and the password `dev-stack` printed. A recorded
transcript of that first run is below.

### Credentials

Console users are rows in the same PostgreSQL database the Control Plane reads at sign-in
([ADR-0047](adr/0047-console-users-in-identity.md)), created through the Control Plane host's own `users` verb over
the same connection string the API uses. Nothing is stored in a file the repository or another service could drift
from, and two Control Plane instances see the same set.

```bash
make users-list                                   # username, actor, project, capabilities, created

# A new operator and the project it owns, together. The first-run path; safe to re-run.
make users-provision USERNAME=alice

# A second operator inside a project that already exists and that this actor owns. The project id is the one the
# actor owns: on a fresh stack project 1 belongs to local-operator, and `users-provision` gave alice a different id.
# Replace 2 with the id `users-provision` printed for alice; project 1 belongs to local-operator on a fresh stack.
make users-create USERNAME=bob ACTOR_ID=alice PROJECT_ID=2 CAPABILITIES="steer tasks"

make users-delete USERNAME=alice
```

A user names an **actor** and a **project**, and every project-scoped request proves the actor owns that project, so
the command refuses a pair it cannot prove ([ADR-0030](adr/0030-project-binding-and-scoped-run-reads.md)). That is why
`users-provision` exists: it finds or creates the actor's project first. `users-create` alone assumes the project is
the actor's already, and defaults to project `1` and the username as the actor. Give `PASSWORD_FILE=<path>` to keep a
chosen password off the command line; a generated one is printed once. The capability names are `steer`,
`checkpoint`, `budget`, `finalize`, `kill`, `tasks`, and the platform-wide `workers` and `metrics`. Identity hashes
the password with its own `PasswordHasher`; no command prints a stored password, because none is stored.

Sign-in is rate-limited per client address (ten a minute) and an account locks after sixteen wrong passwords. An
install behind a proxy needs forwarded headers so the limiter sees the caller, and that pair is only safe with
`KnownProxies`/`KnownNetworks` set to the proxy: a broad trust lets a caller spoof `X-Forwarded-For` and skip the
limiter. It may also tune `ControlPlane:Auth:RateLimitPermitLimit` and `RateLimitWindow`.

If `make dev-stack` reports that the PostgreSQL volume predates the generated password, the volume was created before
this change and still holds the old role password; `make dev-stack-reset CONFIRM=yes` is the fix.

### One source of truth per setting

A host started by hand reads its project's `appsettings.local.json`. A host started by the stack does not: every
setting is an environment variable the script sets, and the script exports `FORGEFLEET_DEV_STACK=1`, so
[`LocalSettingsFileExtensions`](../src/Shared/LocalSettingsFileExtensions.cs) skips the file. The file cannot
override the stack, and the two paths cannot drift.

### Bind address

Every listener is bound to `127.0.0.1` by default, so nothing is reachable from another host. A Worker running in
Kubernetes reaches this stack through the host gateway, which loopback does not serve; set `STACK_BIND=0.0.0.0` for that
case and pair it with the host firewall the local guide requires ([§9](../docs/guides/local-macos-k3s.md#9-security-gate--required-before-running-agents)).
The cluster-side install and its address resolution are in
[the local guide §10.1](guides/local-macos-k3s.md#101-installing-the-platform-on-docker-desktop-kubernetes).

### Restart and reset

`make dev-stack-restart` is safe for state. The Control Plane re-applies migrations at startup, and its runs,
claims, projects, and event log live in PostgreSQL; the Gateway's in-flight reservations are charged or released as
[ADR-0016](adr/0016-cancel-and-failure-charge-the-reservation.md) and
[ADR-0017](adr/0017-lapsed-lease-holds-the-reservation.md) require, so a killed request is neither refunded nor left
holding a slot forever. `make dev-stack-reset` is the destructive start-over: it deletes the PostgreSQL volume,
including the users, and `.dev/` — the generated signing key, Gateway token, and operator password.

### Recorded first run

From a clean clone (`.dev/` and the compose volume absent), `make dev-stack` reaches:

```
Local stack is up (Development only; every port on 127.0.0.1):
  Console       http://127.0.0.1:5173
  Control Plane http://127.0.0.1:5031
  LLM Gateway   http://127.0.0.1:5249
  PostgreSQL    127.0.0.1:54318

Sign in at the console as local-operator with password: <generated>
```

Signing in through the Console's own origin, which is the proxy the browser uses, and reading the operator's task
list:

```bash
# `umask 077` and a private file: the jar holds the session cookie, and curl creates it 0644 by default.
# The password reaches curl on stdin, not on argv: /proc/<pid>/cmdline is readable by another local user.
umask 077
jar=$(mktemp)
body=$(mktemp)
read -r -s -p 'operator password: ' password
echo
# jq builds the body, so a password containing a quote or a backslash cannot break the JSON.
jq -n --arg user local-operator --arg password "$password" \
  '{username: $user, password: $password}' >"$body"
curl -s -c "$jar" -X POST http://127.0.0.1:5173/v1/auth/login \
  -H 'Content-Type: application/json' --data-binary "@$body"
rm -f "$body"
# {"expiresAt":"…"}

curl -s -b "$jar" http://127.0.0.1:5173/v1/auth/me
# {"actorId":"local-operator","projectId":1}

curl -s -b "$jar" http://127.0.0.1:5173/v1/projects/1/tasks
# {"nextTaskId":null,"hasMore":false,"tasks":[]}

rm -f "$jar"   # the jar holds the session cookie
```

`jq` is used for the body so any password is encoded correctly. It is a prerequisite of this manual example, not of
`make dev-stack`, which does not require it.

A script or `curl` that would rather not keep a cookie can send a bearer token instead, minted with
`dotnet user-jwts` as [the Database section](#database) describes: `-H "Authorization: Bearer <token>"`.

`make dev-stack-status` reports each process and its health probe, and lists the users in the database:

```
postgres        PostgreSQL  127.0.0.1:54318            running
gateway         LLM Gateway http://127.0.0.1:5249      running (pid …)
control-plane   Control Plane http://127.0.0.1:5031    running (pid …)
console         Console     http://127.0.0.1:5173      running (pid …)

local-operator	actor=local-operator	project=1	capabilities=steer checkpoint budget finalize kill tasks	created=…
```

## Per-host procedure

> **Single-user only.** The per-host path below uses the compose file's `forgefleet` database password, which is in the
> repository. That is acceptable on one developer's own machine and on nothing else: the database now holds the console
> users, so anyone who can reach it can write an operator. `make dev-stack` generates a password instead and is the
> path to use anywhere the machine is shared.

The rest of this page is the same four components started by hand, one terminal each. It remains the path for
debugging a single host outside the stack, and for the Worker and Supervisor, which the stack does not start. A host
run outside the stack reads its project's `appsettings.local.json` instead of the stack's environment.

## Database

The Control Plane persists runs and commands in PostgreSQL ([SPEC §10](../SPEC.md#10-data-model)).
Start it with compose:

```bash
docker compose up -d
```

That runs `postgres:18-alpine` on **port 54318** (not 5432, to avoid colliding with a
Postgres already on your machine). The Control Plane reads
`ConnectionStrings:ControlPlane` from the ignored
`src/ForgeFleet.ControlPlane/appsettings.local.json`. Create that file with your local
connection string:

```json
{
  "ConnectionStrings": {
    "ControlPlane": "SET_YOUR_CONNECTION_STRING"
  }
}
```

The committed [appsettings.Development.json](../src/ForgeFleet.ControlPlane/appsettings.Development.json)
keeps this setting empty. Run the host from its project directory so the local file is loaded:

```bash
cd src/ForgeFleet.ControlPlane
dotnet run
```

The host applies EF Core migrations at startup and does not seed sample runs. A run is created
through the API rather than by hand; it stays `Pending` until the Worker claims a lease for it,
and a claimed run sits at `Starting` because nothing creates a Job yet:

Development command requests use bearer JWTs. A run is bound to a project, so create one first — a
project is owned by the actor that creates it, and only its owner can act in it
([ADR-0030](adr/0030-project-binding-and-scoped-run-reads.md)). Start the Control Plane, create a
project, and note the `projectId` in the response:

```bash
curl -s http://localhost:5031/v1/projects \
  -H "Authorization: Bearer $OPERATOR_TOKEN" -H 'Content-Type: application/json' \
  -d '{"displayName":"local"}'
# {"projectId":1,"ownerActorId":"local-operator","displayName":"local","createdAt":"…"}
```

Then mint a token that names that project and carries the capabilities it will use. A token with no
`project` claim is refused `403` rather than defaulted into some project, and a token without the
capability a command needs is refused `403` by the authorization policy
([ADR-0031](adr/0031-capabilities-as-authorization-policies.md)):

```bash
dotnet user-jwts create --name local-operator --audience forgefleet-control-plane \
  --claim project=1 --valid-for 1h \
  --claim capabilities=steer --claim capabilities=checkpoint \
  --claim capabilities=budget --claim capabilities=finalize --claim capabilities=kill \
  --claim capabilities=tasks
```

The command capabilities are `steer` (also `Pause`, `Resume`, `RequestStatus`), `checkpoint`, `budget`
(`ExtendBudget`), `finalize` (also `Cancel`), and `kill`. `tasks` is the write authority for task intake:
creating a task and appending a revision that replaces its requirements
([SPEC §11.1](../SPEC.md#111-task-attempt-workspace)). A command type with no policy is refused `403`, not
allowed by default. A token may also use one space-separated `scope` claim with the same names.

`GET /v1/workers` lists the worker registry and needs its own platform-wide capability, `workers`: a worker belongs to
no project, so reading the fleet is a platform-wide read rather than something a project-scoped operator
token implies ([ADR-0033](adr/0033-worker-list-is-a-platform-wide-read.md)). Mint a token with it to use
the list:

```bash
dotnet user-jwts create --name local-operator --audience forgefleet-control-plane \
  --claim capabilities=workers --valid-for 1h
```

The body carries `workers`, each with its `state` and the `readiness` computed at this request's instant
(`Ready`, `Draining`, `Unready`, or `HeartbeatExpired`); `?readiness=Ready` narrows it, and
`NotRegistered` is refused because a worker the platform does not know is not in the registry. A token
without `workers` is `403`, an anonymous caller `401`, and a deregistered worker is absent.

The tool stores the signing key in .NET user-secrets and prints the token. Send it as
`Authorization: Bearer <token>`. A token naming a project its actor does not own is also `403`.

### Operator console sign-in

The console exchanges credentials for a session at `POST /v1/auth/login`; it never asks you to paste a token, and the
token is set as an `HttpOnly` cookie the page cannot read ([ADR-0048](adr/0048-console-session-cookie.md)). A reload
stays signed in because the browser sends the cookie back, and `GET /v1/auth/me` returns the actor and project the
server reads from it. A credential is a row in `control_plane.users`, checked by ASP.NET Core Identity's
`UserManager` and `PasswordHasher` ([ADR-0047](adr/0047-console-users-in-identity.md)), and the endpoint signs with the
same Development key the API validates, so the bearer pipeline accepts what it issues. A non-browser client still uses
`Authorization: Bearer` with a token `dotnet user-jwts` minted, which is what the curl examples below do.

A per-host run seeds one user from configuration, because a fresh database has no row to read. Put it in the ignored
`appsettings.local.json` of the Control Plane:

```json
{
  "ControlPlane": {
    "Auth": {
      "Enabled": true,
      "Bootstrap": {
        "Username": "local-operator",
        "Password": "choose-a-local-password",
        "ActorId": "local-operator",
        "ProjectId": 1,
        "Capabilities": ["steer", "checkpoint", "budget", "finalize", "kill", "tasks"]
      }
    }
  }
}
```

The seed is written into `control_plane.users` once, on startup, and never overwrites an existing user's password.
Everything after it is created with `make users-create` (or the host's `users create` verb). `ActorId` and
`ProjectId` become the token's `sub` and `project` claims, so the actor must own that project
([ADR-0030](adr/0030-project-binding-and-scoped-run-reads.md)). Initialize the signing key once if you have not
minted a token before (this invalidates any token minted earlier):

```bash
cd src/ForgeFleet.ControlPlane
dotnet user-jwts key --reset --force
```

`appsettings.local.json` is gitignored and excluded from the image build context, and the Control Plane Dockerfile
refuses to build if one reaches the publish output, so the seed password never becomes an image layer. `Enabled` is
off by default; an install with no users answers `503`, not `401`-as-any-user, and an invalid username or password is
`401` with reason `InvalidCredentials`. Production still has no issuer: this endpoint is the Development issuer
[ADR-0003](adr/0003-development-jwt-authentication.md) names, and nothing replaces it with an accept-all fallback.

In the browser, run `npm run dev` from `src/ForgeFleet.Console` (it proxies `/v1` to port 5031) and open
`http://127.0.0.1:5173`. A token that expires or is refused makes the API answer `401`, and the console returns to
this sign-in page. For a single-origin deployment, build
[the Control Plane image](../images/control-plane/Dockerfile); it serves the console from `wwwroot`.

With a token in `$OPERATOR_TOKEN`, create a run and read it back:

```bash
curl -s -i http://localhost:5031/v1/agent-runs \
  -H "Authorization: Bearer $OPERATOR_TOKEN" \
  -H "Idempotency-Key: create-task42-001" \
  -H 'Content-Type: application/json' \
  -d '{"taskId":42,"requirementsRevision":1,"agentId":"dotnet-developer","attemptId":"attempt-42","durationMinutes":90}'
```

The body names the task by its minted integer id and pins the immutable requirements revision the run
executes. A superseded revision or a second run for the same revision answers `409` with a machine-readable
reason and writes nothing. The `201` carries `Location: /v1/agent-runs/<id>`, where `<id>` is an integer: the run id is assigned by
the database, so a create body never contains one and an id in the body is a `400` for an unknown field. Repeating the same request with the same
`Idempotency-Key` answers `200` with the original run and creates nothing; reusing the attempt id
under a different key is `409`, and so is a retry of a run that has already passed its deadline.
Identifiers and the key are capped at 200 characters, and the lifetime at 90 minutes, so an
oversized value is a `400` rather than a `500`. `GET /v1/agent-runs/<id>` reports the stored state
(`Pending` until the Worker claims it, then `Starting`), and an unknown id is `404`. A run created by
another project is also `404`, never `403`: the read is filtered by the caller's project, so a `403`
would confirm the id exists ([ADR-0030](adr/0030-project-binding-and-scoped-run-reads.md)). Naming a
project in the run body is a `400` for an unknown field, because the project comes from the token.

Outside Development, no authentication scheme is configured, so run and command requests fail
closed with `401` until a production issuer is selected. See the
[dotnet user-jwts documentation](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/jwt-authn?view=aspnetcore-10.0).

### Delivering commands to the Worker

A submitted command stays `Accepted` until a worker pulls it, then moves to `Delivered`,
`Acknowledged`, and `Applied`. With a worker holding a lease, inspect one command as the operator:

```bash
curl -s http://localhost:5031/v1/agent-runs/<runId>/commands/<commandId> \
  -H "Authorization: Bearer $OPERATOR_TOKEN"
```

`deliveryStatus` reports the state that stands; an unknown command is `404`. The worker pulls by hand
with the token whose subject is its own worker id (`$WORKER_TOKEN`), passing the lease, its epoch, and
the last sequence it finished with:

```bash
curl -s "http://localhost:5031/v1/workers/worker-local/runs/<runId>/commands?leaseId=<leaseId>&leaseEpoch=1&afterSequence=0" \
  -H "Authorization: Bearer $WORKER_TOKEN"
```

The body carries `commands`, `nextSequence`, and `hasMore`; an empty batch is a normal `200`. A stale
epoch is a `409` naming the `fence`, so a worker that lost the run learns it instead of draining
another worker's commands. Report the outcome with `Acknowledged`, `Applied`, or `Failed`:

```bash
curl -s -X POST "http://localhost:5031/v1/workers/worker-local/runs/<runId>/commands/<commandId>/acknowledgement" \
  -H "Authorization: Bearer $WORKER_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"leaseId":"<leaseId>","leaseEpoch":1,"status":"Acknowledged"}'
```

The pull reads the command table and advances a delivery only through `CommandDelivery.TryAdvance`;
it never applies a command to a runtime. The transport is the Development bearer token, not the
mutual-TLS outbound channel [SPEC §6.1](../SPEC.md#61-what-runs-where) wants
([ADR-0022](adr/0022-command-delivery-pull.md)).

### Running the Worker

The Worker claims a lease for a pending run, pulls that run's commands and acknowledges them as
received, and gives the lease up on shutdown. By default it creates no namespace, starts no agent, and applies no
command to a runtime. Enabling `Worker:Workspace` (below) adds per-attempt namespace provisioning; starting an agent also
needs `Worker:Workspace:Agent:Enabled=true` and a digest-pinned `Image`, because starting a runtime is a separate decision
from owning a namespace. Give it the Control Plane's URL and a Development token whose subject is the worker id:

```bash
cd src/ForgeFleet.ControlPlane
dotnet user-jwts create --name worker-local --audience forgefleet-control-plane --valid-for 8h -o token
```

Copy that token into `src/ForgeFleet.Worker/appsettings.local.json` (gitignored; see
[the example](../src/ForgeFleet.Worker/appsettings.local.json.example)), set
`Worker:ControlPlane:BaseUrl` to the Control Plane's URL, and run from the Worker's directory:

```bash
cd src/ForgeFleet.Worker
dotnet run
```

On start the Worker registers with the Control Plane, then claims. Create a run with the Control
Plane running and the Worker logs the claim at lease epoch `1`; a second claim for the same run
returns `204` until the lease lapses or is released. The Worker marks itself `Draining` on `Ctrl+C`,
releases its lease, then deregisters. It refuses to start without a URL and a token, and also when it
cannot register, rather than idling as if healthy
([SPEC §19 LC-09](../SPEC.md#19-reliability-data-and-operations)).

#### Provisioning the attempt namespace

The Worker can also create the per-attempt namespace, workspace PVC, quota, `LimitRange`,
token-less ServiceAccount, and default-deny network policies from a fixed template, and delete them
once the run finishes ([ADR-0028](adr/0028-worker-workspace-reconciler.md)). It is **off by default**,
so a Worker pointed only at a Control Plane does not need a cluster. To enable it, set in
`src/ForgeFleet.Worker/appsettings.local.json`:

```json
{
  "Worker": {
    "Workspace": {
      "Enabled": true,
      "StorageClass": "local-path",
      "PvcSize": "10Gi",
      "Gateway": { "Namespace": "platform", "Port": 8080 },
      "ReconcileInterval": "00:00:30",
      "MaxCleanupPerPass": 10
    }
  }
}
```

`Gateway:Namespace` is required when the workspace is enabled: the attempt reaches the LLM Gateway
directly, and an enabled Worker with no Gateway peer refuses to start rather than rendering a
workspace that cannot make its first model call. The same rule covers `EgressProxy` and `Dns`, and the
template's other required values such as `ReclaimPolicy`: a namespace that is not a DNS-1123 label, a port
outside 1..65535, or a blank reclaim policy is refused at startup, because the template rejects it later
and that exception is not a provision outcome the loop retries. The Gateway's own policy is
[charts/forgefleet-gateway](../charts/forgefleet-gateway/README.md), which admits attempt namespaces
on the same port and renders the Gateway's own egress (cluster DNS plus the provider the operator
names).

The Worker reads the in-cluster configuration when it runs in a Pod and the kubeconfig otherwise, and
proves its authority with a `SelfSubjectAccessReview` before registering: it needs `get`, `create`, `update`,
and `delete` on `namespaces`, `get`, `create`, and `update` on `serviceaccounts`, `persistentvolumeclaims`,
`resourcequotas`, `limitranges`, and `networkpolicies` in the namespaces it creates, and `get` on the configured
StorageClass so the Worker can confirm its reclaim policy. A denial stops the
Worker — it never falls back to another namespace or `default`
([SPEC §19](../SPEC.md#19-reliability-data-and-operations)). The Worker ServiceAccount and its
Role/ClusterRole are not charted yet; state the permissions in the PR rather than installing
`cluster-admin`.

A claim is refused `409` to a worker the platform cannot vouch for: register first, and keep the
registration heartbeat inside `ControlPlane:Worker:HeartbeatTimeout` (default 45 s). Drive the
registration by hand with the worker token (`$WORKER_TOKEN`):

```bash
# Register or refresh; a restart returns the same worker with 200, not a second one.
curl -s -X PUT http://localhost:5031/v1/workers/worker-local \
  -H "Authorization: Bearer $WORKER_TOKEN" -H 'Content-Type: application/json' \
  -d '{"capabilities":["kubernetes"]}'
# Liveness; returns the state the Control Plane assigns.
curl -s -X POST http://localhost:5031/v1/workers/worker-local/heartbeat -H "Authorization: Bearer $WORKER_TOKEN"
# Deregister; idempotent.
curl -s -X DELETE http://localhost:5031/v1/workers/worker-local -H "Authorization: Bearer $WORKER_TOKEN"
```

`state` in the body may be `Ready` or `Draining`; `Unready` is refused because it is the platform's
verdict, not the worker's ([ADR-0025](adr/0025-worker-registration-and-readiness.md)).

The worker id must equal the token's subject, because the Control Plane refuses a worker acting under
another identity; this is Development authentication, not a production worker identity
([ADR-0003](adr/0003-development-jwt-authentication.md), [ADR-0021](adr/0021-lease-lifecycle-and-expiry.md)).

Migrations live in
[src/ForgeFleet.ControlPlane/Persistence/Migrations](../src/ForgeFleet.ControlPlane/Persistence/Migrations).
After changing the model:

```bash
dotnet ef migrations add <Name> --project src/ForgeFleet.ControlPlane   --output-dir Persistence/Migrations
```

### Host verbs

The Control Plane binary also carries commands that run before the host starts, so the schema and the credentials a
deployment needs come from the same image and the same code as the API:

```bash
dotnet run --project src/ForgeFleet.ControlPlane -- migrate
dotnet run --project src/ForgeFleet.ControlPlane -- token --actor-id worker-local
```

`migrate` applies the migrations and exits, so a deployment can make migration an ordered step instead of racing several
replicas' startup migration. The local install keeps the Control Plane on the host, where it migrates before it serves, so
this install path does not run the verb; a future in-cluster Control Plane chart would call it from a pre-install hook.
`token` prints a Development bearer token to stdout — a credential, so redirect it into a `0600` file, and note that it
expires after `ControlPlane:Auth:Lifetime` (one hour by default). Both take the same configuration the host does, which is
why they are the host's verbs rather than a second tool. ADR-0003, ADR-0047.

### One migration

The Control Plane's migration history is a single `Initial` that declares the final schema, because no database has
ever been deployed ([ADR-0030](adr/0030-project-binding-and-scoped-run-reads.md#the-schema-is-created-in-one-migration-with-the-right-types-from-the-start)).
From here it is **append-only**: once a migration has run against a database worth keeping, squashing it destroys the
record of how that database reached the current shape. If your local volume predates a squash, `make dev-stack-reset`
is the intended fix.

## Build and test

```bash
dotnet build ForgeFleet.sln -warnaserror
dotnet test ForgeFleet.sln
```

The integration tests use Testcontainers and start their own PostgreSQL, so they do not
need `docker compose up`. They do need a running Docker daemon.

Build output goes to `artifacts/` (`Directory.Build.props`), which is gitignored.

`tests/unit` holds five suites: `ForgeFleet.Contracts.Tests` (pure domain),
`ForgeFleet.ControlPlane.Tests` (PostgreSQL integration, needs Docker),
`ForgeFleet.Worker.Tests` (the Worker loop around a scripted Control Plane),
`ForgeFleet.LlmGateway.Tests` (the real gateway pipeline around a fake provider), and
`ForgeFleet.Integrations.Tests` (the real token client around a fake GitHub handler). All but the
Control Plane suite need no external service, so they run anywhere.

## Secrets

Real credentials never enter the repository. `.gitignore` blocks `appsettings.local.json`
and `appsettings.<Environment>.local.json` in every project.

**Use `appsettings.local.json` in the project that needs the setting.** Each project gets
its own file with only the keys that project uses; there is no shared secret file to keep
in sync.

```bash
cp src/ForgeFleet.LlmGateway/appsettings.local.json.example \
   src/ForgeFleet.LlmGateway/appsettings.local.json
# then edit it
```

The file is loaded **only** when `ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT` is
`Development`, and **not** when `FORGEFLEET_DEV_STACK=1` is set — the marker [`make dev-stack`](#local-stack) exports
so its environment is the only configuration source. A stack run therefore ignores the file, and a per-host run
still uses it.

> **The working directory must be the project directory.** Configuration uses a relative
> file name, resolved against the current directory. The editor launch profiles
> (`.vscode/launch.json`) set this correctly. Running the built DLL by hand from the
> repository root loads no configuration at all, and the process starts with empty
> settings rather than failing loudly.

`appsettings.local.json` is intended for local keys. If you prefer to keep secrets out of
the working tree entirely, user-secrets work too and are also environment-scoped:

```bash
dotnet user-secrets --project src/ForgeFleet.LlmGateway set LlmGateway:Provider:ApiKey "<key>"
```

Verify nothing accidental is staged before committing:

```bash
git status --short
git diff --cached --name-only | grep -E 'appsettings\..*local' && echo 'STOP: secret staged'
```

The local stack's generated secrets — the signing key, the Gateway operator token, and the operator's password — live
in `.dev/`, which is gitignored the same way; `make dev-stack-reset` deletes them and they never belong in a commit. A
console user is not a file: it is a row in `control_plane.users` whose password Identity stores only as a hash
([ADR-0047](adr/0047-console-users-in-identity.md)).

## LLM Gateway database

The Gateway keeps issued grants and their budget ledger in PostgreSQL
([ADR-0011](adr/0011-stateless-services-and-grant-persistence.md)), so it holds no request state
and can run as several instances. It uses the same compose instance as the Control Plane, on port
54318, under its own connection string:

```json
{
  "ConnectionStrings": {
    "LlmGateway": "Host=localhost;Port=54318;Database=forgefleet;Username=forgefleet;Password=forgefleet"
  }
}
```

The committed [appsettings.Development.json](../src/ForgeFleet.LlmGateway/appsettings.Development.json)
already points at that database, so `dotnet run` works after `docker compose up -d`. The host
applies migrations at startup (switch off with `LlmGateway:MigrateOnStartup=false`).

**A missing connection string is an error in every environment, Development included.** There is no
in-process store and no flag to enable one; the Gateway's endpoint tests run against PostgreSQL via
Testcontainers for the same reason — see
[ADR-0011](adr/0011-stateless-services-and-grant-persistence.md).

## Database layout

One PostgreSQL server holds **one database with one schema per service** (`control_plane`,
`llm_gateway`). Each schema has its own `__EFMigrationsHistory`, so a migration or rollback in one
service never reasons about another's history. This keeps a single container for local development
without letting two contexts contend for the same table names.

Migrations live in
[src/ForgeFleet.LlmGateway/Persistence/Migrations](../src/ForgeFleet.LlmGateway/Persistence/Migrations):

```bash
ConnectionStrings__LlmGateway="Host=localhost;Port=54318;Database=forgefleet;Username=forgefleet;Password=forgefleet" \
  dotnet ef migrations add <Name> --project src/ForgeFleet.LlmGateway --output-dir Persistence/Migrations
```

## Provider

The LLM Gateway speaks an OpenAI-compatible wire API
([SPEC §15](../SPEC.md#15-llm-gateway-and-budget-accounting)). The reference provider is Ollama
Cloud; `LlmGateway:Provider:BaseUrl` and the model allowlist live in
[appsettings.json](../src/ForgeFleet.LlmGateway/appsettings.json), and the key comes from one of the
two options above.

The upstream key is never exposed to an agent. An agent presents an opaque, attempt-scoped token
and the Gateway maps it to a grant ([ADR-0008](adr/0008-attempt-scoped-llm-tokens.md),
[SPEC LLM-01](../SPEC.md#151-functional-requirements)). Minting needs the Gateway's own operator
credential, so set it in the same local file:

```json
{
  "LlmGateway": {
    "OperatorToken": "<openssl rand -hex 32>",
    "Provider": { "ApiKey": "<provider key>" }
  }
}
```

With that in place a token is minted once per attempt:

```bash
curl -s http://localhost:5000/v1/attempt-grants \
  -H "Authorization: Bearer $OPERATOR_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"attemptId":"local-attempt-1"}'
```

The response contains the only copy of the token. The Gateway stores its hash. A worked smoke test,
including what a pass looks like and what is still unverified, is in
[M0 evidence](m0-poc.md#gate-1--copilot-byok-through-the-gateway).

## GitHub App

The Integrations process mints short-lived installation tokens
([ADR-0010](adr/0010-github-app-installation-tokens.md)). It needs an App id, an installation id,
and a private key **outside this checkout**, readable only by you:

```bash
install -m 600 ~/secrets/forgefleet-app.pem /run/user/$(id -u)/forgefleet-app.pem
```

```json
{
  "Integrations": {
    "GitHub": {
      "App": {
        "AppId": "<app id>",
        "InstallationId": "<installation id>",
        "PrivateKeyPath": "/run/user/1000/forgefleet-app.pem"
      }
    }
  }
}
```

Put that in `src/ForgeFleet.Integrations/appsettings.local.json`. The App block is nested because that
is the shape the Control Plane binds too: both hosts share one `GitHubIntegrationOptions`, so the same
file works in either project ([ADR-0039](adr/0039-installation-token-sealed-at-rest.md)). A key inside
the repository or a configured workspace root is refused at runtime, as is a group- or world-readable
one.

The **Control Plane** mints the same kind of token at lease claim, so an agent can clone, branch, and open a PR
without the App key ([ADR-0039](adr/0039-installation-token-sealed-at-rest.md)). To enable it, give that host the
App identity plus a 32-byte sealing key, in `src/ForgeFleet.ControlPlane/appsettings.local.json`:

```json
{
  "Integrations": {
    "GitHub": {
      "Enabled": true,
      "App": {
        "AppId": "<app id>",
        "InstallationId": "<installation id>",
        "PrivateKeyPath": "/run/user/1000/forgefleet-app.pem"
      },
      "TokenSealingKey": "<base64 of 32 random bytes>"
    }
  }
}
```

`Enabled: true` makes every coordinate required: a host missing one refuses to **start**, naming the
field, rather than answering every claim with `503`. Generate the sealing key with
`openssl rand -base64 32` and keep it out of the database — it is what makes the sealed token useless
to anyone who can read a backup. Losing it means those tokens lapse at their own hour instead of being
revoked. Leaving `Enabled` false is the default: the Control Plane starts and a claim simply carries no
`installationToken`.

Then:

```bash
cd src/ForgeFleet.Integrations
ASPNETCORE_ENVIRONMENT=Development dotnet run -- issue --repo forge-fleet/forge-fleet
```

The argument is `owner/name` but only the **name** reaches GitHub: the owner is already determined
by `InstallationId`, and a token can only be scoped to repositories that installation covers. The
owner part exists so the command reads like the reference people copy from GitHub, not because it
selects anything.

The editor launch profile prompts for this value (`.vscode/launch.json` → `inputs`), defaulting to
the repository itself, so a run against a placeholder is impossible.

It prints the token's expiry and permissions, never the token.

## M0 PoC checks

Both need Docker only — no cluster, no credential:

```bash
./scripts/m0/verify-multiarch.sh
./scripts/m0/verify-buildkit-sandbox.sh
```

The second starts a rootless BuildKit daemon, so it needs a Docker daemon that can run a
privileged daemon container. What these prove, and what they do not, is in
[M0 evidence](m0-poc.md).

## Documentation

- [AGENTS.md](../AGENTS.md) — rules and current state of the codebase
- [ADR index](adr/README.md) — architectural decisions, starting with
  [ADR-0001](adr/0001-dotnet-modular-monolith.md) on the project layout
- [M0 evidence](m0-poc.md) — what the proof of concept demonstrated, and what it did not
- [Infrastructure management](architecture/infrastructure-management.md) — designed GitOps and
  installation layer; nothing in it is deployed
- [Local macOS/K3s guide](guides/local-macos-k3s.md) — design for the single-machine execution
  cluster
- [Threat model](security/threat-model.md) — assets, trust boundaries, and which controls actually
  exist
- [Egress profiles](egress-profiles.md) — the destination allowlist model, catalogue, and compiler
- [SPEC.md](../SPEC.md) — the requirements this repository implements

When editing a document, check by hand that every relative link resolves from that file's
directory and every `#anchor` matches its target heading. The anchor format is described in
[AGENTS.md](../AGENTS.md#anchor-format).
