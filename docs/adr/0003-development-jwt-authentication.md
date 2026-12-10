# ADR-0003: Development JWT Authentication

|                  |                                                                                                                                                                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (Development only), superseded in part by [ADR-0047](0047-console-users-in-identity.md) and [ADR-0048](0048-console-session-cookie.md)                                                                                                                                                     |
| **Date**         | 2026-12-01                                                                                                                                                                      |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) |
| **Related**      | [ADR index](README.md) · [ADR-0007](0007-command-application-layer.md) · [ADR-0047](0047-console-users-in-identity.md)                                                                                                          |
| **Verification** | [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs) · [LoginEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/LoginEndpointTests.cs) · [ConsoleServingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ConsoleServingTests.cs) |

## Context

Command actors must come from authenticated identity, never from client-supplied JSON
([SPEC §9.1](../../SPEC.md#91-command-authorization-and-precedence)). The Development-only
local-operator handler accepted every caller without credentials, which was convenient but
did not exercise token validation.

The production identity provider and authorization policy remain undecided. The pending
production configuration must not be replaced by an accept-all fallback.

## Decision

In Development, the Control Plane uses the standard JWT bearer scheme. Developers issue
project-scoped local tokens with `dotnet user-jwts`; the signing key is stored in .NET
user-secrets, while issuer and audience metadata are Development configuration. This lets
local requests exercise the same bearer-token validation pipeline without committing a key.

The console signs in at `POST /v1/auth/login` with a username and password. The user is a row in
`control_plane.users`, an ASP.NET Core Identity user created through `UserManager`, and the endpoint
signs with the same Development key, so the token it returns is accepted by the bearer scheme above;
the actor, project, and capabilities are the user's stored claims, and the request cannot choose
them ([ADR-0047](0047-console-users-in-identity.md)). The token is set as an `HttpOnly` session cookie
and the SPA never reads it ([ADR-0048](0048-console-session-cookie.md)); the body carries only the expiry.
No long-lived secret is placed in `localStorage` or session storage. Login is disabled unless `ControlPlane:Auth:Enabled` is set, and an install with no users
answers `401` rather than accepting every caller.

Outside Development, no authentication scheme is registered. Command requests remain
unauthorized until a trusted production issuer and authorization policy are selected. This
decision covers authentication for the current command API; it does not implement project
role authorization.

## Consequences

- Local command requests require a valid bearer JWT instead of being authenticated implicitly.
- The console can sign in with a configured operator instead of a pasted developer token, and the
  minted token carries the same `project` and `capabilities` claims the API already reads.
- The local signing key remains in the developer's user-secrets store; the configured password lives
  in the ignored `appsettings.local.json`, never in the repository.
- Production command requests fail closed; selecting a production issuer and authorization
  model requires a later ADR that supersedes this one. The login endpoint is not a production issuer
  and is unavailable unless explicitly enabled.

## Verification

The endpoint tests exercise actor extraction from an authenticated principal and the anonymous
401 path using a test authentication handler. Local token creation and signing-key storage are
provided by `dotnet user-jwts`. `LoginEndpointTests` covers a configured credential minting a signed
token with the project and capabilities, the minted token reaching the real JWT bearer handler and
the task policy refusing it `403` for the capability it lacks, an invalid credential answering `401`,
an unknown body field answering `400`, a credential naming an unknown capability failing startup, and
a disabled login answering `503`. `ConsoleServingTests` supplies a temporary
`wwwroot/index.html` and proves a browser route is served while an unmatched `/v1` path stays a `404`,
which is the one-origin shape the Control Plane image builds.
