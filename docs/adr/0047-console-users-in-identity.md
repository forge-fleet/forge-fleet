# ADR-0047: Console users are Identity rows in PostgreSQL, managed by a host command

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| **Spec**         | [§9.1 Capabilities and authorization](../../SPEC.md#91-capabilities-and-authorization) · [§10 Data model](../../SPEC.md#10-data-model) · [§7 Deployment topology](../../SPEC.md#7-deployment-topology-and-sizing) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                        |
| **Related**      | [ADR-0003](0003-development-jwt-authentication.md) the Development issuer · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project binding · [ADR-0031](0031-capabilities-as-authorization-policies.md) capability names · [ADR-0046](0046-local-dev-stack.md) the local stack · [issue #118](https://github.com/forge-fleet/forge-fleet/issues/118)                                                                                                     |
| **Verification** | [UserStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/UserStoreTests.cs) against real PostgreSQL: a created user authenticates, the row holds Identity's hash rather than the password, a wrong password and an unknown user are the same answer, the username is unique, the seed never rotates a password. [LoginEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/LoginEndpointTests.cs) drive the endpoint and the real bearer pipeline. |

## Context

The console signs in at `POST /v1/auth/login`, and the endpoint mints a project-scoped token. The first
implementation read its credentials from `ControlPlane:Auth:Credentials` in configuration. That made every user a
deployment artifact: adding or removing one meant editing a file and restarting, a second Control Plane instance saw a
different set if its file differed, and the repository had no path to create a user at all — which
[issue #118](https://github.com/forge-fleet/forge-fleet/issues/118) needs for the local stack's first run.

A second attempt stored users in a JSON file beside the host. That was worse: it moved request state onto a process's
disk, which AGENTS rule 4 and [SPEC §7](../../SPEC.md#7-deployment-topology-and-sizing) forbid, and the file was not
the state the login path actually read from another instance.

## Decision

**A user is a row in `control_plane.users`, and it is an ASP.NET Core Identity `IdentityUser`.** The Control Plane's
`DbContext` derives from `IdentityDbContext<User>`, so the password hash, the unique normalized username, and the
password format are Identity's `UserManager` and `PasswordHasher`, not this repository's. The three claims a token
needs — `ActorId`, `ProjectId`, and `Capabilities` — are columns on the user, and the project is a foreign key so a
credential cannot outlive the project it names.

Login is one lookup plus `CheckPasswordAsync`. An unknown user and a wrong password both answer `401`: the endpoint
does not distinguish them, and Identity's verification runs for a found user either way.

**The `users` verb of the Control Plane host creates and deletes them.** `dotnet run --project src/ForgeFleet.ControlPlane
-- users list|create|delete|provision`, reached as `make users-list`, `users-create`, and `users-delete`. It is the host
binary's own command over the same connection string and the same `UserManager` a sign-in uses, so there is no second
writer of the schema, no second password rule, and no second connection string to drift. `provision` is the stack's
idempotent first-run path: it creates the operator's project and the user that owns it, and never rotates a password.

**One user may be seeded from configuration, and only one.** `ControlPlane:Auth:Bootstrap` names the user a fresh
database gets so someone can sign in before any row exists. It is written into the table once, at startup, and an
existing row is updated only in its claims. Every later user is created through the command.

**No UI for user management.** The console has no user-administration surface; creating and deleting users is an
operator task performed where an operator already has the deployment's credentials.

### Why Identity rather than a hand-written hash

A console password needs a salted, iterated digest and a constant-time comparison, and a user table needs a unique
username index and a password policy. Writing those by hand means re-deriving PBKDF2 parameters, the storage format
for a salt and iteration count, and the timing guarantee — each of which an existing, audited implementation already
gets right. Identity is the standard .NET answer and it is already the framework this host runs on.

### Why the host command rather than SQL or a separate tool

- **The rules live once.** The capability vocabulary is `ControlPlaneCapabilities.All`, the usable-user rule is
  `UserRules`, and the password rule is Identity's configured policy. A psql script or a standalone tool would copy
  all three and drift from the host that enforces them.
- **The command fails the same way the host does.** It runs the host's own options binding and validation, so a user
  it writes cannot be one the host refuses to start on.
- **It is not an endpoint.** There is no privilege escalation surface: creating a user is not a thing the API can do,
  only a thing an operator with database credentials can do.

## Consequences

- A user survives a restart and is visible to every instance, because it is a row and not configuration.
- The host must be able to reach PostgreSQL to create a user, which it already must for every other operation; a
  `users` command run against a fresh database applies migrations rather than requiring a first boot.
- Identity adds its tables (`AspNetUsers`-style, here `users` plus the role, claim, login, and token tables) to the
  `control_plane` schema, created by the same migration. Because nothing has been deployed, the Control Plane's history
  was squashed into one `Initial` that includes them, rather than a chain that adds them to an existing schema.
- Sign-in is rate-limited per client address (ten a minute by default) and an account locks after the budget plus six
  failures. The threshold is derived from the budget, not hardcoded above it, so raising the permit limit cannot put
  the lock back inside one window. Two residuals are accepted and stated: a caller who waits for the next window can
  still lock an operator for fifteen minutes, which is the cost of having a lock at all; and **the limiter is per
  process**, so with several instances a caller can spend the budget against each one, which makes the lock a database
  row the only cross-instance control. A shared budget needs a durable counter — the same table the user store already
  writes — and is not part of this change. The generated 64-hex password
  makes guessing infeasible, so the lock is defense in depth, not the primary control. Both numbers are settings
  (`ControlPlane:Auth:RateLimitPermitLimit` and `RateLimitWindow`), because an install behind a proxy that fronts many
  clients needs a different budget. A proxy deployment must also enable forwarded headers **with
  `KnownProxies`/`KnownNetworks` set to that proxy** — a broad trust lets a caller spoof `X-Forwarded-For` and skip
  the limiter entirely.
- The password policy is a length floor without character-class rules, because a generated password's strength is its
  length and a class rule would reject a strong generated value without adding to a guess's cost. That policy belongs
  to the host (`ControlPlane`'s `IdentityOptions`); a tool that wrote users without it could produce a row the host
  refuses, which is a reason the verb is the host's.
- The bootstrap seam is a second way for a user to exist. It is bounded to one seed that never overwrites a password,
  but a deployment that stops using it leaves that setting as a trap for a later operator; the setting is documented as
  a seed, not a store.

## Verification

`UserStoreTests` runs the real `UserManager` over Testcontainers PostgreSQL and asserts the properties sign-in relies
on: a created user authenticates, the stored column is Identity's hash (`PasswordHash` does not contain the plaintext),
a wrong password and an unknown user are both `null`, the unique username index refuses a duplicate, `EnsureAsync`
refreshes claims but not the password, and `DeleteAsync` removes the row. `LoginEndpointTests` drive
`POST /v1/auth/login` through the host: a token carries the user's project and capabilities, a user created after
startup signs in without a restart, the minted token passes the real JWT bearer handler, a burst of wrong passwords is
`429`, and an account locks after the configured failures. `UsersCommandTests` pin the argument surface: an unknown
option, a non-positive project id, a capability outside the vocabulary, a password file instead of an argument, and a
refusal to write a user for a project its actor does not own. The local stack's
recorded first run in [dev-setup](../dev-setup.md#recorded-first-run) is the end-to-end evidence: `make dev-stack`,
sign in, read the operator's project's task list.
