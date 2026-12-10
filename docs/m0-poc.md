# M0 proof of concept — evidence

This records what the M0 PoC in [SPEC §21](../SPEC.md#21-roadmap) actually demonstrated, on what
machine, and what remains unverified. It is deliberately narrow: the gate is "all four work
without broad credentials", not "the platform works".

Status values mirror [§27](../SPEC.md#27-contract-status): `Verified` means something in this
repository tests the property; `Blocked` means the environment here could not check it; `Not run`
means it is described and was not executed.

| Gate                                | Status                                                    | Evidence                                                                                                                 |
| ----------------------------------- | --------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------ |
| 1. Copilot BYOK through the Gateway | Partly verified — automated; no real provider in this run | [ADR-0008](adr/0008-attempt-scoped-llm-tokens.md), `ForgeFleet.LlmGateway.Tests`                                         |
| 2. GitHub App installation token    | Partly verified — automated; no real GitHub in this run   | [ADR-0010](adr/0010-github-app-installation-tokens.md), `ForgeFleet.Integrations.Tests`                                  |
| 3. Cross-architecture images        | Verified locally                                          | [verify-multiarch.sh](../scripts/m0/verify-multiarch.sh)                                                                 |
| 4. BuildKit sandbox                 | Verified locally                                          | [ADR-0009](adr/0009-buildkit-sandbox-profile.md), [verify-buildkit-sandbox.sh](../scripts/m0/verify-buildkit-sandbox.sh) |
| 5. Agent image (Pi)                 | Partly verified — offline checks and one real completion  | [verify-agent-image.sh](../scripts/m0/verify-agent-image.sh)                                                             |

## Where each gate lives

| Gate | Code                                                                                                         | ADR                                                | Check                                                                  |
| ---- | ------------------------------------------------------------------------------------------------------------ | -------------------------------------------------- | ---------------------------------------------------------------------- |
| 1    | [src/ForgeFleet.LlmGateway](../src/ForgeFleet.LlmGateway) · [Contracts/Llm](../src/ForgeFleet.Contracts/Llm) | [0008](adr/0008-attempt-scoped-llm-tokens.md)      | `dotnet test tests/unit/ForgeFleet.LlmGateway.Tests`                   |
| 2    | [src/ForgeFleet.Integrations](../src/ForgeFleet.Integrations)                                                | [0010](adr/0010-github-app-installation-tokens.md) | `dotnet test tests/unit/ForgeFleet.Integrations.Tests`                 |
| 3    | [images/gateway](../images/gateway)                                                                          | [0008](adr/0008-attempt-scoped-llm-tokens.md)      | [verify-multiarch.sh](../scripts/m0/verify-multiarch.sh)               |
| 4    | [images/buildkit-sandbox](../images/buildkit-sandbox)                                                        | [0009](adr/0009-buildkit-sandbox-profile.md)       | [verify-buildkit-sandbox.sh](../scripts/m0/verify-buildkit-sandbox.sh) |

## What the automated suite proves, and what it does not

The tests use test doubles for the two external services, which is the only way CI can run them
without credentials. That means:

- **Proved:** Forge Fleet's own rules — token scoping, budget reservation and reconcile, key
  confinement, refusal precedence, least-privilege request shape, JWT signing, key-location
  guarding.
- **Not proved by the suite:** that Ollama Cloud accepts the request, that Copilot CLI authenticates
  with the attempt token, that GitHub grants the token, or that a real installation token works.

The last column of the table says which of those was run on this machine. Nothing in this document
claims a real-provider integration where only a double was used.

## Gate 1 — Copilot BYOK through the Gateway

**Requirement.** Route a model request through the Gateway with an opaque, attempt-scoped token;
keep the provider key only on the Gateway; show the key never reaches the caller or the logs.

**Demonstrated.**

- `AttemptToken` mints a 256-bit random value; the Gateway stores only its SHA-256 and finds a
  grant by hash. A test asserts the raw token is absent from the store.
- `ModelAccessGrant.Evaluate` refuses an unknown, expired, or revoked token, a model outside the
  allowlist, a spent request cap, and a second concurrent request — each with a distinct reason
  and HTTP status.
- `HttpProviderClient` is the only type that reads the key. It builds the URL from configuration
  plus a fixed path and refuses redirects, so a request cannot choose where it goes.
- `/healthz` reports `keyConfigured` and never the value; `/v1/usage/{attempt}` returns records of
  model, usage, latency, and status without prompt or response bodies, from the shared database so a
  second instance answers identically.
- Budget is reserved before forwarding (input estimate plus the output cap), reconciled from the
  provider's `usage`, and held as unknown when usage is missing or the transport fails.

**State, revised.** Grants, their budget ledger, and the usage records that `/v1/usage` serves moved
to PostgreSQL after the first cut, because a `ConcurrentDictionary` on a singleton means two
instances disagree and an attempt with `maxConcurrentRequests: 1` can run two requests at once. See
[ADR-0011](adr/0011-stateless-services-and-grant-persistence.md). Verified with two Gateway
processes against one database: a token minted on instance A was accepted on instance B, and
revoking it on A made B answer `401 TokenRevoked` — the row, not the process, is the source of
truth.

**In-flight accounting, revised.** The concurrency slot was a counter that only the claiming process
could release, so a crash between claim and release left the attempt refused for its whole TTL. A
live request is now a lease row with an expiry that the running request renews on a heartbeat, and
the claiming transaction prunes expired rows before it counts, so a crashed process frees its slot
once the lease passes and an honest long request keeps its slot. See
[ADR-0012](adr/0012-crash-safe-in-flight-request-accounting.md). Verified against real PostgreSQL
with a test that abandons a claim and then recovers it, a test that renews a claim past several
lease windows and is not killed, and an endpoint test that blocks the provider, advances the clock,
and shows the slot is still held while the request runs. All use a fake provider and a manual clock;
a real multi-minute provider call and a real network partition are not exercised.

**Budget reservations, revised.** The reservation had the same crash-fragility the concurrency slot
did: the amounts lived on the grant row with no expiry, so a process that died between reserve and
settle consumed the attempt's budget for the rest of its TTL — conservatively, never overspending, but
refusing work that would have fit and, for a request-capped grant, permanently consuming a request
slot. The reservation is now recorded on the claim row and returned by the same in-transaction prune
that reclaims the expired claim. See
[ADR-0015](adr/0015-claim-scoped-budget-reservations.md). Verified against real PostgreSQL with a test
that abandons a reservation and recovers it once its hold passes, a test that a settled request is
not returned to the budget by expiry, and an endpoint test that drives the same window through the
booted pipeline. A real process kill is not exercised.

**Lapsed leases, revised.** ADR-0015 released a reservation when its claim's *lease* expired, which
equated "no heartbeat" with "nothing will ever bill this". A request can outlive its lease while the
provider is still generating; the next claim then pruned the row and returned the budget, and the
eventual settle found nothing and dropped the provider's reported usage — an under-count in the
unsafe direction ([#15](https://github.com/forge-fleet/forge-fleet/issues/15)). A lapsed lease now
reclaims the concurrency slot immediately but holds its reservation until a second, longer deadline
(`LapsedHoldDuration`, default fifteen minutes) has passed, so a request that outlives its lease
still settles and is charged. See
[ADR-0017](adr/0017-lapsed-lease-holds-the-reservation.md). Verified against real PostgreSQL with
store tests that a lapsed claim's late settle and late charge are not no-ops, an endpoint test that
blocks the provider, advances the clock past the lease, prunes with a second claim, then releases the
provider and asserts the ledger holds the reported usage, and the untouched tests that a genuinely
abandoned claim is still released and a charge after the hold does not double-charge. A real process
kill and a heartbeat failing against a real provider are not exercised.

**Cancellation and failure, revised.** With the reservation on the claim, a cancelled request had two
statements of "nothing was spent" and could take the wrong one: a client disconnect while the provider
call was in flight settled with no observation and then ran the release-as-unused path, so a
cancelled request could cost *less* than a settled one against the same body. A request the provider
was handed is now charged its reservation as actual usage — a known worst case, not unknown spend —
and settle, charge, and expiry are three distinct outcomes. See
[ADR-0016](adr/0016-cancel-and-failure-charge-the-reservation.md). Verified against real PostgreSQL
with a test that cancels an in-flight request and asserts the ledger is not lower than a comparable
settle (it fails if the settle-as-unknown path is restored), a transport-failure test, a test that an
unexpected post-forward exception is charged by the disposal backstop, and store tests that a charged
claim is not returned by expiry and a late charge does not double-charge. A real client timeout and a
provider that keeps billing after the Gateway stops reading are not exercised.

**The finalization reserve, revised.** The reserve was subtracted from every ordinary request's usable
budget and no path could spend it, so a finalizing run was refused budget that existed for it — the
safe-but-stuck direction of SPEC §15.2. A flag on the mint request would have fixed it the wrong way:
the ordinary attempt token lives in the agent's workspace, so a flag it can set is the agent raising its
own ceiling. The reserve is instead reachable only through a separate finalization credential with its
own scope, minted by the operator on the transition to finalizing, which shares the attempt's single
ledger so neither credential can exceed the overall hard limit; revoking the ordinary scope replaces
ordinary access and leaves finalization working. See
[ADR-0018](adr/0018-finalization-credential-spends-the-reserve.md). Verified against real PostgreSQL
with tests that an ordinary credential cannot reach the reserve while the finalization one can, that
both share one ledger, that a scoped revoke leaves finalization usable while an unscoped one withdraws
both, that attaching a credential does not reset spend, and an endpoint test that drives the whole
sequence through the mint and revoke surfaces. A transition driven by a running run is not exercised,
because no component creates runs yet.

**The finalization reserve for requests, revised.** ADR-0018 reached the reserve for token budgets but
left the request cap grant-wide and checked before the credential's scope, so an attempt that reached
the soft limit — the one path SPEC §11.2 names for finalization — had almost certainly spent its
requests and was refused. The request allowance and its counter are now per credential, and the grant
row keeps the attempt-wide ceiling as the sum of the credentials' allowances, checked in the same
locked claim transaction. A finalization mint's request limit also takes effect instead of being
discarded. See [ADR-0019](adr/0019-per-credential-request-counting.md). Verified against real
PostgreSQL with a test that spends the ordinary cap, mints the finalization credential, and asserts
the next finalization request is allowed while the ordinary one stays refused; tests that the ceiling
bounds both credentials together; and an endpoint test that drives the same sequence through the mint
surface.

**Not run here.** A request to a real provider. To run it:

```bash
cp src/ForgeFleet.LlmGateway/appsettings.local.json.example \
   src/ForgeFleet.LlmGateway/appsettings.local.json
# fill in OperatorToken (openssl rand -hex 32) and Provider:ApiKey, then:
cd src/ForgeFleet.LlmGateway
ASPNETCORE_ENVIRONMENT=Development dotnet run
```

```bash
OPERATOR=$(jq -r .LlmGateway.OperatorToken ../appsettings.local.json)

# mint an attempt token; the response contains the only copy of the token
curl -s http://localhost:5000/v1/attempt-grants \
  -H "Authorization: Bearer $OPERATOR" \
  -H 'Content-Type: application/json' \
  -d '{"attemptId":"smoke-1"}' | tee /tmp/grant.json

TOKEN=$(jq -r .token /tmp/grant.json)

curl -s http://localhost:5000/v1/chat/completions \
  -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"model":"deepseek-v4.1-flash:cloud","messages":[{"role":"user","content":"reply with the word pong"}]}'
```

A pass is: a `200` with the provider's own body, and `Provider:ApiKey` appearing nowhere in that
body, the response headers, or the process log. **This was not executed in this session; treat the
gate as verified for policy and unverified for the real provider until it is.**

**Open.** Provider-specific usage accounting and Copilot CLI's exact BYOK authentication flow
remain open per [§15](../SPEC.md#15-llm-gateway-and-budget-accounting) and
[ADR-0006](adr/README.md). Streaming is now forwarded and metered — a `stream: true` request is an
event stream that settles on the provider's reported usage and charges its reservation when the
stream breaks ([ADR-0038](adr/0038-gateway-streams-and-charges-a-broken-stream.md)) — but tool-call
fidelity through the stream against a real provider is still unverified.

## Gate 2 — GitHub App installation token

**Requirement.** Issue a short-lived installation token with only the required permissions, keep
the App private key out of source control and away from agent workloads, and do not substitute a
broad personal access token.

**Demonstrated.**

- The request names its repositories and an allowlisted permission set; the body is asserted
  field by field.
- A permission outside the allowlist, or an empty repository list, is refused **before** any
  network call.
- The App JWT is `RS256`, verifies against the key's public half, and has `exp - iat` inside
  GitHub's ten-minute cap.
- `PrivateKeyGuard` refuses a key inside the repository or a configured workspace root, a missing
  key, and a group- or world-readable key.
- Tests generate a throwaway RSA key in memory; no key is committed.

**Not run here.** App registration and a real token exchange. To run it, register a GitHub App
with the permissions in `GitHubPermission.AttemptDefaults`, put the `.pem` outside the checkout at
mode `0600`, and set `Integrations:GitHub:App:AppId`, `InstallationId`, and `PrivateKeyPath` in
`src/ForgeFleet.Integrations/appsettings.local.json` — nested under `App`, the shape the Control Plane
binds too ([dev setup](dev-setup.md#github-app), [ADR-0039](adr/0039-installation-token-sealed-at-rest.md)). Then:

```bash
cd src/ForgeFleet.Integrations
ASPNETCORE_ENVIRONMENT=Development dotnet run -- issue --repo <owner>/<name>
```

A pass is an `issued:` line, never a token on stdout, and the same token working for a `contents`
write but not for an administrative API. **Not executed in this session.**

## Gate 3 — Cross-architecture images

**Requirement.** Build the PoC image for `linux/amd64` and `linux/arm64`; verify the published
manifest includes both.

**Demonstrated.** `./scripts/m0/verify-multiarch.sh` builds `images/gateway/Dockerfile` with
`--platform linux/amd64,linux/arm64` and inspects the resulting OCI index. It counts only image
manifests, so buildx's `unknown/unknown` attestation entries cannot make the check pass on one
architecture.

Observed on this machine (Apple Silicon, Docker 29.9.3, buildx v0.38.1):

```text
== platforms present in the local OCI archive for forgefleet/gateway:20261201-m0
  linux/amd64
  linux/arm64
  PASS  linux/amd64 present
  PASS  linux/arm64 present
multi-architecture verification PASSED
```

The check runs in [.github/workflows/images.yml](../.github/workflows/images.yml), filtered to the
image inputs because it is expensive. It is intentionally not a required status check: a filtered
workflow reports nothing on unrelated changes, so requiring it would block those merges. See
[AGENTS.md](../AGENTS.md).

**Not run.** A push to a registry and an inspect of the registry-side manifest
(`--push <ref>`), because no registry credentials were available. The same script covers it.

**Also not run.** Executing the image on each architecture. The manifest proves both were built;
it does not prove the gateway runs on arm64 under a real provider.

## Gate 4 — BuildKit sandbox

**Requirement.** Build untrusted project input without exposing the host Docker socket, host
credentials, or unrestricted host mounts, and add reproducible evidence rather than inferring
safety from a successful build.

**Demonstrated.** `./scripts/m0/verify-buildkit-sandbox.sh` runs a rootless BuildKit daemon with
no Docker socket and no host bind, then asserts, inside a build that fails on any violation:

| Property                                            | Check                                                                  |
| --------------------------------------------------- | ---------------------------------------------------------------------- |
| No Docker socket                                    | `/var/run/docker.sock` is not a socket                                 |
| No host filesystem                                  | `/run/host` and `/host` do not exist                                   |
| No host credentials                                 | `/root/.ssh`, `/root/.aws`, `/root/.config` absent                     |
| No inherited credential variables                   | no `*TOKEN*`, `*KEY*`, `*SECRET*`, `*PASSWORD*` in the environment     |
| No daemon filesystem                                | `buildkitd.toml`, `/var/lib/buildkit`, `/run/buildkit` are not visible |
| No network when forced off                          | an HTTP GET fails                                                      |
| No mounting, no device nodes, no host block devices | `mount`, `mknod` refused; `/dev/vda`, `/dev/sda`, `/dev/nvme0` absent  |

It also proves the checks discriminate:

- `--opt force-network-mode=none` blocks egress, while the same build without it reaches the
  network. (`--opt network=none` is accepted and does nothing — that is why the script uses the
  force flag.)
- A hostile `RUN --network=host` is refused with `network.host is not allowed`.
- `--allow security.insecure` and `--allow network.host` are both refused by the daemon.
- The daemon's own `HostConfig` shows `Privileged=false` and no `docker.sock` or `/` bind.

Observed on this machine: `sandbox verification PASSED`, all checks.

**Not run.** The same checks against the real K3s builder, on arm64, or with concurrent builds.
See [ADR-0009](adr/0009-buildkit-sandbox-profile.md) for why those remain open.

## Gate 5 — the Pi agent image

**Requirement.** An agent image that installs Pi at a pinned version, runs non-root, ships no
credential, takes its provider configuration at start, and reuses a workspace rather than re-cloning
over it (issues [#95](https://github.com/forge-fleet/forge-fleet/issues/95) and
[#77](https://github.com/forge-fleet/forge-fleet/issues/77) for the Copilot sibling).

**Shape.** A base image, [images/agent-pi](../images/agent-pi), and one flavour per language runtime:
[images/agent-pi-dotnet](../images/agent-pi-dotnet) and
[images/agent-pi-java](../images/agent-pi-java). Each flavour is a Dockerfile that does `FROM` the
base, so the Pi pin, the `gh` checksums, and the entrypoint exist exactly once. The base also carries
`verify-runtime`, a shared check that refuses a runtime whose libraries do not resolve or whose
version prefix is unexpected; it caught a wrong Java version string at build time rather than at first
run.

The Supervisor is a **separate image**, [images/supervisor](../images/supervisor), and no agent image
contains it ([ADR-0044](adr/0044-supervisor-is-a-separate-image.md)). It is a self-contained
single-file binary on a digest-pinned `runtime-deps` base, compiled for both architectures from the SDK on
the build platform, so the .NET SDK never enters an agent layer. The intended deployment is a sidecar
beside the agent in the attempt Pod: the agent process then shares neither a PID namespace nor an
environment with the process holding the Control Plane credential, which closes the `/proc` exposure a
same-container Supervisor has. How the Pod wires the two — and who claims the lease — is
[#87](https://github.com/forge-fleet/forge-fleet/issues/87).

**Demonstrated.** `./scripts/m0/verify-agent-image.sh` builds the base and both flavours and asserts:

| Property                                     | Check                                                                                                                                                                                                          |
| -------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pi --version` equals `ARG PI_VERSION`       | prints `1.8.0`                                                                                                                                                                                                 |
| Every image runs as non-root                 | `id -u` is `10001` in all three                                                                                                                                                                                |
| Every flavour carries its runtime            | `dotnet --version` is `11.0.x`; `java --version` starts `openjdk 25.`                                                                                                                                          |
| The scripting runtime is present             | `python3`, `pip3`, and `node` each answer `--version` in the base — the interpreter SPEC [AC-02](../SPEC.md#201-platform-ac) names, and the one an agent reaches for when a shell one-liner will not do        |
| Helm can lint and render the platform chart  | `helm lint` and `helm template` against [charts/forgefleet](../charts/forgefleet) succeed as uid 10001 — a version string alone would not prove the binary can do the job                                      |
| The .NET agent can actually build            | `dotnet new console` + `dotnet build` as uid 10001 — `dotnet --version` alone passes on an image whose `/home/agent/.dotnet` is root-owned, which fails the agent's first real build                           |
| The Java caches are usable                   | `/home/agent/.m2` and `.gradle` exist and are writable as uid 10001                                                                                                                                            |
| No credential, no provider                   | a scan finds no key material, no `auth.json`, no agent state directory, and **no provider hostname or model id** — and the same scan finds a canary planted in a container, so an empty result means something |
| Generated config is private                  | `models.json` and `settings.json` are `0600` in a `0700` directory, and the directory is gone after the process exits                                                                                          |
| A supplied config is honoured                | a non-empty `~/.pi/agent` or `PI_CODING_AGENT_DIR` is used as given, never rewritten, never deleted, and needs no `PI_API_KEY`                                                                                 |
| The provider key is not inherited            | `PI_API_KEY` is unset for the agent command, and the key is present in the generated `models.json`                                                                                                             |
| Project resources are not trusted            | `--no-approve` is in the argument vector the entrypoint builds                                                                                                                                                 |
| The model window is declared, not guessed    | `PI_CONTEXT_WINDOW`/`PI_MAX_OUTPUT_TOKENS` reach `models.json` as numbers when set and are absent when unset, so Pi's 128000/16384 defaults stand rather than a value the image invented; a non-numeric value refuses to start |
| The agent cannot rewrite the entrypoint      | both scripts are root-owned `0755` and not writable as uid 10001                                                                                                                                               |
| A missing key fails closed                   | the container exits non-zero when it must generate and `PI_API_KEY` is absent                                                                                                                                  |
| The checkout is reused                       | a second start over an existing checkout keeps a file written after the first                                                                                                                                  |
| The GitHub token is not the model credential | `git` and `gh` receive it; `models.json` never contains it                                                                                                                                                     |
| Auth prompts fail closed                     | `GIT_TERMINAL_PROMPT=0` and `GH_PROMPT_DISABLED=1` by default, so a missing token refuses instead of waiting for a human; `AGENT_ALLOW_INTERACTIVE_AUTH=1` re-enables both, for a local debugging session      |

`--with-completion` additionally calls a real OpenAI-compatible endpoint. On this machine it ran
against a local Ollama server with `gemma4:12b`, and Pi answered through it — so the entrypoint, the
generated `models.json`, and Pi's own provider handling are proven together. The image itself contains
no reference to that endpoint: the operator supplies it.

**Not run.** The completion against a hosted provider; a real GitHub installation token; the published
registry image for **amd64** (the arm64 manifest was pulled and exercised, see below); a real mounted
volume (the probes create the directory inside the container); and the Copilot image, which is a
separate issue.

**A published image caught what the checks missed.** The `agent-pi-dotnet` image published from
`e4550fd` fails the agent's first build — `Access to the path '/home/agent/.dotnet/…sentinel' is
denied` — because the Dockerfile ran `dotnet` as root with `HOME=/home/agent` and left the SDK state
root-owned. `dotnet --version` never touches that path, so the check passed. Pulling the published
digest reproduced it; the Dockerfile now hands those directories to uid 10001, and the gate builds a
console project as that uid rather than asking for a version.

**Distribution.** The Pi package is MIT and the base is Apache-2.0. The images are published only from
`main` by [.github/workflows/agent-images.yml](../.github/workflows/agent-images.yml), which rebuilds
only the images a change affects — a base change rebuilds the flavours, and a flavour-only change
rebuilds that flavour. The licensing question in
[SPEC §24](../SPEC.md#24-open-source-and-licensing) is answered for Pi and remains open for Copilot
CLI.

## Blockers and limitations recorded honestly

- **No real provider or GitHub App run in this session.** Both gates are verified for policy and
  request shape by doubles, not against the live services. This is stated in
  [§27](../SPEC.md#27-contract-status) by leaving the relevant rows short of `Implemented`.
- **No registry push from a local session.** Cross-architecture is proven by a local OCI index, not by
  a manifest this repository pushed by hand. The agent images are pushed by CI from `main`; the
  gateway's `--push` mode exists but was not exercised.
- **Sandbox verification needs a Docker daemon** that can run a privileged daemon container.
  Where it cannot, the gate is blocked rather than passed.
- Every image base is pinned by **digest only**, across [images/gateway](../images/gateway),
  [images/agent-pi](../images/agent-pi), and the two flavour directories. A digest does not say which
  release it is, so `scripts/m0/check-base-images.sh` reports the digest each tag currently resolves
  to; a mismatch means a deliberate bump is due. Never re-tag in place.
