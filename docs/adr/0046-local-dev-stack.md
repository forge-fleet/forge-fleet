# ADR-0046: The local trusted stack is a repository script over host processes

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| **Spec**         | [§13 Deployment topology](../../SPEC.md#13-deployment-topology-and-sizing) · [§9.1 Capabilities](../../SPEC.md#91-capabilities-and-authorization) · [§19 LC-09](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                                                                             |
| **Related**      | [ADR-0003](0003-development-jwt-authentication.md) the Development issuer · [ADR-0023](0023-durable-agent-event-log.md) the event log · [ADR-0016](0016-cancel-and-failure-charge-the-reservation.md) and [ADR-0017](0017-lapsed-lease-holds-the-reservation.md) restart safety in the Gateway · [ADR-0044](0044-supervisor-is-a-separate-image.md) the agent is a container, not a host process · [issue #118](https://github.com/forge-fleet/forge-fleet/issues/118) · [dev-setup](../dev-setup.md) |
| **Verification** | `make dev-stack` on a clean clone, then the transcript in [dev-setup § Local stack](../dev-setup.md#local-stack): sign in at the console and read the operator's project's task list. `make dev-stack-status` reports each process. The C# `users` command has no dedicated test class; its rules are the host's own startup validation (`ConsoleCredentialRules`), exercised by `LoginEndpointTests`.                                                                                                |

## Context

Issue [#118](https://github.com/forge-fleet/forge-fleet/issues/118) asks for one command that starts the four trusted
components a developer iterates on — PostgreSQL, the Control Plane, the LLM Gateway, and the Console — and stops and
reports them. Two requirements narrow the shape before any tool is compared:

- **A code change must be picked up without an image rebuild.** The .NET hosts reload and the Console hot-updates.
- **Credentials are generated per run and are not in the repository.** The Gateway operator token and the
  Development signing key are produced by the first start, and the console operator's password is generated too.

The Console is a Vite dev server, not a static bundle, in every option below; the question is only how the three
other processes and the database are supervised.

## Decision

A repository-owned shell script, [`scripts/dev/stack.sh`](../../scripts/dev/stack.sh), reached through `make dev-stack`,
`dev-stack-down`, `dev-stack-restart`, `dev-stack-status`, and `dev-stack-reset`. It runs PostgreSQL from the existing
[`docker-compose.yml`](../../docker-compose.yml) and the two .NET hosts and the Console as host processes:

- each .NET host runs under `dotnet watch` with hot reload, so an edit is a reload rather than a rebuild of an image;
- the Console runs Vite's dev server with HMR;
- every listener is bound to `127.0.0.1` — the two hosts by `ASPNETCORE_URLS`, Vite by `server.host`, the database by
  the compose `ports` host address;
- the first start generates `.dev/signing-key`, `.dev/gateway-token`, and `.dev/operator-password` (mode `0600`,
  gitignored) and provisions the operator in PostgreSQL. `reset` deletes `.dev/` and the database volume.

The script is a supervisor in the smallest sense: one pid file per process, a log file per process, and a `/healthz`
probe before it reports started. It also owns the two decisions a hand-run procedure kept getting wrong.

### One configuration source per setting

A host run outside the stack reads its project's `appsettings.local.json`. Inside the stack, every setting is an
environment variable the script sets, and the script exports `FORGEFLEET_DEV_STACK=1`, which
[`LocalSettingsFileExtensions.ShouldLoad`](../../src/Shared/LocalSettingsFileExtensions.cs) reads to skip the file
entirely. Configuration is added in provider order and the file would otherwise win over the environment, so loading
both would let a stale local file silently override the stack — the drift between the two paths this issue forbids.

### Users are rows, and the host that owns them creates them

A console user is a row in `control_plane.users`, an ASP.NET Core Identity `IdentityUser`, and the first start
provisions one through the Control Plane's own `users provision` verb over the same PostgreSQL connection string the
API uses. The verb is the host binary, not a second program, so the capability vocabulary, the usable-user rule, the
password hash, and the connection string are the host's. It does not overwrite an existing user's password, so a
restart keeps the credential. The decision and its rejected alternatives are
[ADR-0047](0047-console-users-in-identity.md); this ADR only places it in the loop.

### The agent is deliberately absent

[ADR-0044](0044-supervisor-is-a-separate-image.md) made the Supervisor its own container in an attempt Pod, and the
repository URL arrives in the lease. A compose service that ran `pi` would be a fourth way to start an agent that
bypasses the lease. The stack starts no agent, no Supervisor, and no Job; that path is [issue #87](https://github.com/forge-fleet/forge-fleet/issues/87)
and [issue #76](https://github.com/forge-fleet/forge-fleet/issues/76).

### Restart is safe, and reset is not

`down` and `restart` keep the PostgreSQL volume. The Control Plane re-applies migrations at startup and keeps its
runs, claims, and event log in PostgreSQL; the Gateway's in-flight reservations are charged or released by
[ADR-0016](0016-cancel-and-failure-charge-the-reservation.md) and [ADR-0017](0017-lapsed-lease-holds-the-reservation.md),
so a killed request cannot be silently refunded or leak a hold. `reset` stops the stack, removes the volume, and
deletes `.dev/`; the script says so before it does it, and the Make target exists only behind that message.

## Rejected alternatives

- **Compose for all four.** It fails the no-rebuild requirement: a source change needs a new image, which is the
  loop this issue exists to remove. It would also need volume-mounted sources and `dotnet watch` inside a container,
  and the Console still has to run as a dev server.
- **A Procfile supervisor (overmind, honcho, foreman).** The right shape, but a tool that is not on a contributor's
  machine by default, and each one brings its own Procfile dialect, restart policy, and port model for four
  processes. The script is a hundred lines of the part the repository actually needs, with no new prerequisite.
- **.NET Aspire.** It models exactly this graph and adds a dashboard, but it is a new project with its own package
  references and a second place to describe the same components; nothing in SPEC §13 asks for it, and the dashboard
  duplicates what `dev-stack-status` and the logs already answer. Complexity with no requirement behind it.

## Consequences

- A contributor needs Docker, the .NET SDK, and Node — the same tools the repository already requires — and nothing
  else. `docker compose up -d` and the per-host procedure in [dev-setup](../dev-setup.md) still work unchanged.
- The script is the one place that knows the development ports. `VITE_CONTROL_PLANE_URL` overrides the Console's
  default so a change to the Control Plane port is a one-line change here rather than two.
- The `users` verb is a developer command inside the Control Plane binary. It costs one early dispatch in
  [`Program.cs`](../../src/ForgeFleet.ControlPlane/Program.cs), and it means a credential can only be written by the
  same assembly that validates it. It is not an endpoint and is not reachable over HTTP.
- Nothing here is deployed. The stack is Development-only, and the compose file's only published port is on
  loopback.

## Verification

The recorded first-run transcript is in [dev-setup § Local stack](../dev-setup.md#local-stack): a clean `make
dev-stack`, the console URL, sign-in with the printed operator, and the operator's project's task list answering
`200`. `make dev-stack-status` is the process report. `make dev-stack-restart` is what proves the restart-safety
claim: the operator and its project survive, because the user row is in the volume and the password that names it is
in `.dev/`, which `down` does not touch.
