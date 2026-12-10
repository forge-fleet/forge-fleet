# ADR-0048: The console session is an HttpOnly cookie, not a token in the body

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (Development issuer; PoC)                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| **Spec**         | [§9.1 Capabilities and authorization](../../SPEC.md#91-capabilities-and-authorization) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.10 Telegram and UI](../../SPEC.md#1610-telegram-and-ui) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                    |
| **Related**      | [ADR-0003](0003-development-jwt-authentication.md) the Development issuer (superseded in part) · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) the project claim · [ADR-0031](0031-capabilities-as-authorization-policies.md) capability policies · [ADR-0047](0047-console-users-in-identity.md) the user row · [issue #118](https://github.com/forge-fleet/forge-fleet/issues/118)                                                                                 |
| **Verification** | [LoginEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/LoginEndpointTests.cs) — the login sets an `HttpOnly`, `SameSite=Lax` cookie and no token in the body; the cookie alone authenticates `GET /v1/auth/me` and a capability-gated write; logout clears it; `/v1/auth/me` is `401` without it. [LoginPage.test.tsx](../../src/ForgeFleet.Console/src/test/LoginPage.test.tsx) — the console signs in from `/v1/auth/me`, not from the body, and stores nothing. |

## Context

The first console sign-in returned the JWT in the response body, and the SPA kept it in React state
([ADR-0003](0003-development-jwt-authentication.md)). Two consequences became a problem once the console was actually
used:

- **A reload signed the operator out.** React state does not survive `location.reload`, and the issue's local loop
  reloads constantly under Vite HMR. Re-authenticating on every refresh is friction with no security benefit.
- **A token in script-reachable memory is a token a script can exfiltrate.** The credential carries `kill` and
  `finalize` over every run in the project. Any cross-site-scripting defect in the SPA would hand an attacker a
  credential that acts *as the operator*, for its whole lifetime, with no cookie flag or origin restriction to stop
  the theft.

The console and the API are served from one origin in every deployment shape: Vite proxies `/v1` in Development, and
the Control Plane image serves the SPA from `wwwroot` in a deployment. The console has no need to read its own token;
it only needs the browser to send it.

## Decision

**The login response sets the session as an `HttpOnly` cookie and returns no token.** `POST /v1/auth/login` mints the
same JWT it always did and writes it into `forgefleet-session`: `HttpOnly`, `SameSite=Lax`, `Path=/`, and `Secure`.
The console never sees the value. A reload is authenticated by the browser sending the
cookie back; `GET /v1/auth/me` answers with the actor and project the server read from it, and the console builds its
session from that.

**The cookie carries the JWT, and the existing bearer handler validates it.** `JwtBearerOptions.Events.OnMessageReceived`
falls back to the cookie's value when the request has no `Authorization` header. Every claim, the signing-key
validation, and every capability policy is unchanged; only the transport differs. A worker or a `curl` caller that
sends a header is untouched, and a header still wins when both are present.

**`SameSite=Lax` is the cross-site defense, so no separate CSRF token is needed.** A cross-site form `POST` does not
carry a `Lax` cookie, and the console makes no state-changing `GET`. The API remains same-origin with the console.

**`Secure` is unconditional, and the cookie has no `__Host-` prefix.** A browser treats `127.0.0.1` and `localhost`
as trustworthy origins and waives the https requirement for `Secure` there, so the Development loop keeps working
while a deployed https host is covered by the same flag. The `__Host-` prefix is not used because it also forbids a
`Domain` and requires the exact `Path=/`, adding a rule to keep in step without changing what a same-origin cookie
can do here.

**Sign-out clears the cookie, and the token is not revoked.** `POST /v1/auth/logout` deletes the cookie and answers
`204`. The minted JWT stays valid until its own `exp`, because it is stateless; a server-side revocation list is not
part of this decision and does not need to be, for a token that lives an hour.

## Rejected alternatives

- **Keep the token in the body and persist it in `sessionStorage`.** It would survive a reload, but it trades the
  reload friction for a script-readable credential. That is the leak this ADR exists to close, so it is the wrong
  direction.
- **A server-side session with its own cookie and an in-memory ticket store.** A ticket store is per-instance state,
  which AGENTS rule 4 forbids; a database-backed session is a new table and a lookup on *every* request for a
  credential the JWT already carries. The stateless JWT in a protected cookie gets the same browser behaviour with no
  new state.
- **A `Bearer` token in an `Authorization` header assembled by the SPA from a readable cookie.** Defeats the point:
  a readable cookie is a stealable one, and it needs script to build the header, so an XSS can read it.

## Consequences

- A reload stays signed in, and an expired or cleared cookie returns the console to sign-in on the next `401`.
- The token is not in any script-reachable place. A cross-origin site cannot read or (with `Lax`) send the cookie, so a
  stolen-token attack now requires a browser exploit rather than a page-script bug.
- A non-browser client keeps working with `Authorization: Bearer`. The cookie is additive, not a replacement for the
  worker-facing contract.
- `Secure` is set even on the http Development loop, which works because a browser waives it for a loopback origin. A
  future production issuer ([ADR-0003](0003-development-jwt-authentication.md)) inherits this transport and must not
  weaken it.
- Session lifetime is the token's `exp` (one hour, `ControlPlane:Auth:Lifetime`); there is no sliding renewal and no
  "remember me".

## Verification

`LoginEndpointTests` drives the real pipeline: the login sets the cookie with `HttpOnly` and `SameSite=Lax` and returns
no `token` field; the cookie alone authenticates a capability-gated `POST` (a `403` proves identity survived, a `401`
would prove it did not); `GET /v1/auth/me` returns the actor and project from the cookie and is `401` without it; and
`POST /v1/auth/logout` answers `204` with a cookie whose value is cleared. `LoginPage.test.tsx` asserts the console
signs in from `/v1/auth/me`, that the login response body has no token, and that neither `localStorage` nor
`sessionStorage` is written.
