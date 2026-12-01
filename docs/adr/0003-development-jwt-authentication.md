# ADR-0003: Development JWT Authentication

|                  |                                                                                                                                                                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (Development only)                                                                                                                                                     |
| **Date**         | 2026-12-01                                                                                                                                                                      |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) |
| **Related**      | [ADR index](README.md) · [ADR-0007](0007-command-application-layer.md)                                                                                                          |
| **Verification** | [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs)                                                                        |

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

Outside Development, no authentication scheme is registered. Command requests remain
unauthorized until a trusted production issuer and authorization policy are selected. This
decision covers authentication for the current command API; it does not implement project
role authorization.

## Consequences

- Local command requests require a valid bearer JWT instead of being authenticated implicitly.
- The local signing key remains in the developer's user-secrets store.
- Production command requests fail closed; selecting a production issuer and authorization
  model requires a later ADR that supersedes this one.

## Verification

The endpoint tests exercise actor extraction from an authenticated principal and the anonymous
401 path using a test authentication handler. Local token creation and signing-key storage are
provided by `dotnet user-jwts`.
