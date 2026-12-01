# ADR-0010: GitHub App installation tokens, minted outside the agent

|                  |                                                                                                                                                                                                                                                                                                                        |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                   |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                             |
| **Spec**         | [§18.1 GitHub token lifecycle](../../SPEC.md#181-github-token-lifecycle) · [SEC-05](../../SPEC.md#17-security-and-managed-egress) · [§21 M0](../../SPEC.md#21-roadmap)                                                                                                                                                 |
| **Related**      | [ADR index](README.md) · [ADR-0001](0001-dotnet-modular-monolith.md) · [M0 evidence](../m0-poc.md)                                                                                                                                                                                                                     |
| **Verification** | [GitHubInstallationTokenTests](../../tests/unit/ForgeFleet.Integrations.Tests/GitHubInstallationTokenTests.cs) · [GitHubAppJwtSignerTests](../../tests/unit/ForgeFleet.Integrations.Tests/GitHubAppJwtSignerTests.cs) · [PrivateKeyGuardTests](../../tests/unit/ForgeFleet.Integrations.Tests/PrivateKeyGuardTests.cs) |

## Context

[§18.1](../../SPEC.md#181-github-token-lifecycle) requires a one-hour installation token, issued
only for specific repositories and permissions, with the App private key never in the Pod. The M0
gate adds "without broad credentials": a personal access token is not an acceptable substitute,
because it is neither short-lived nor scoped to an installation.

The key question is not how to sign a JWT — that is a library call — but where the key is allowed
to live and what stops a run from quietly falling back to something broader.

## Decision

**The token is minted by the `Integrations` process, which is separate from the agent.** This
follows [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach): a process that
holds sensitive credentials runs apart from the workloads that must not see them. The agent
receives only the minted installation token, which expires within the hour.

**Least privilege is an allowlist, not a caller default.** `GitHubPermission` admits a fixed set
of names (`contents`, `pull_requests`, `issues`, `metadata`, `checks`, `statuses`, `actions`) at
`read` or `write`, and the client refuses anything else before the network call. A request for
`administration: write` fails with an explicit integration error rather than being granted or
silently downgraded ([§16.3](../../SPEC.md#163-steering-modes)). An empty repository list is also
refused, because GitHub would read it as "every installed repository".

**The endpoint is configuration plus a fixed path, and the id cannot escape it.** The client
resolves `app/installations/{id}/access_tokens` under `ApiBaseUrl`, so no caller-supplied value
chooses a host or a route. The installation id is still validated as digits: without that,
`../` in the id would let URI resolution climb out of the fixed path and reach a different GitHub
endpoint. It stays on the configured host, so this was never request smuggling — it was a
configuration typo reaching an API route the client was not audited for, and it is now refused.

**The key location is checked, not trusted.** `PrivateKeyGuard` refuses a key that is inside the
repository checkout or a configured workspace root, does not exist, or is group- or world-readable
on Unix. Both sides of that comparison are canonicalized first: a symlink can name a file inside
the checkout while living outside it, and on macOS `/var` and `/tmp` are links, so a path compared
as typed would not match the root's real location. Case is folded on Windows and macOS, whose
default filesystems are case-insensitive — a case variant names the same directory, and treating it
as different would be a bypass rather than a strictness. A malformed key surfaces as `PrivateKeyRejectedException`, so a bad key cannot be
mistaken for an authentication failure and retried with a broader credential.

**The App JWT is short and back-dated.** `iat` is set back by a skew allowance and `exp` stays
inside GitHub's ten-minute cap; the JWT authenticates the App only to mint a narrower token, and
the installation token's own one-hour cap is re-checked after GitHub answers.

**The signature padding is part of the protocol, not a choice.** `RS256` means
RSASSA-PKCS1-v1_5 with SHA-256 ([RFC 7518 §3.3](https://www.rfc-editor.org/rfc/rfc7518#section-3.3)),
and GitHub requires that `alg`. PKCS#1 v1.5 is therefore deliberate; PSS is generally the better
scheme but produces a token GitHub rejects. Static analysis flags every PKCS#1 v1.5 use, so the
padding is a single named constant with a justified suppression and a test that asserts the
signature verifies under PKCS#1 v1.5 and *not* under PSS — a future "harden the padding" change
fails the build rather than the login.

**Nothing secret is logged or echoed.** The CLI prints the token's expiry, repository count, and
permission list — never the token. Error messages carry the HTTP status, not the response body,
because GitHub bodies can echo request metadata.

## Consequences

- The PoC mint path is a one-shot CLI (`issue --repo owner/name [--permission name:level]`). There
  is no broker, no caching, no refresh before expiry, and no revocation endpoint. Those are
  [§18.1](../../SPEC.md#181-github-token-lifecycle) M4 concerns.
- The guard checks location and mode, not file ownership by a service account, and not whether a
  container runtime mounted the path. Kubernetes and the deployment shape enforce the rest.
- The tests substitute GitHub with a handler. They prove the request Forge Fleet makes and the
  token it accepts; they do not prove GitHub grants it. A real smoke test, and the App
  registration it needs, are described in [M0 evidence](../m0-poc.md) and are not automated.
- `GH_TOKEN` reaches the agent process and therefore any code in the same environment. That
  residual risk is accepted in [§18.1](../../SPEC.md#181-github-token-lifecycle); the PoC does not
  reduce it.

## Verification

`dotnet test ForgeFleet.sln`. The integration tests assert the exact permissions and repositories
in the request body, that an installation id containing path separators or a query is refused
before any network call, that a broad permission and an empty repository list are refused before
any network call, that a refused request reports its status but not its body, that the JWT verifies
against the key's public half with `RS256`, that the signature uses PKCS#1 v1.5 and not PSS, that
`exp - iat` stays within GitHub's cap, and that the guard rejects keys inside a forbidden root or
with loose permissions.
