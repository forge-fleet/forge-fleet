# ADR-0043: Immediate steering reaches a live Pi session through a pinned extension channel

|                    |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**         | Accepted (PoC, adapter-level); deployment evidence pending |
| **Date**           | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Spec**           | [§16.3 Steering modes](../../SPEC.md#163-steering-modes) · [§16.7 Supervisor and runtime adapter](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                                                                                                                                                               |
| **Related**        | [ADR-0041](0041-pi-rpc-runtime-adapter.md) the Pi RPC adapter · [ADR-0008](0008-attempt-scoped-llm-tokens.md) attempt-scoped credentials · [issue #110](https://github.com/forge-fleet/forge-fleet/issues/110) · [issue #117](https://github.com/forge-fleet/forge-fleet/issues/117) deployment evidence · [issue #94](https://github.com/forge-fleet/forge-fleet/issues/94)                                                                                                                                                                                                                                                                    |
| **Verification**   | [PiRpcAgentRuntimeTests](../../tests/unit/ForgeFleet.Supervisor.Tests/PiRpcAgentRuntimeTests.cs) · [SteerKeyTests](../../tests/unit/ForgeFleet.Contracts.Tests/SteerKeyTests.cs) · [SupervisorRuntimeOptionsTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorRuntimeOptionsTests.cs) · [verify-agent-image.sh](../../scripts/m0/verify-agent-image.sh) · [FakeSteerExtension](../../tests/unit/ForgeFleet.Supervisor.Tests/FakeSteerExtension.cs) |

## Context

[ADR-0041](0041-pi-rpc-runtime-adapter.md) shipped the Pi RPC adapter queue-only: Pi's RPC `steer` command queues a
message for the next safe point, and the adapter explicitly refused `Immediate` rather than calling the queued
command under another name. Issue #110 asks for real Immediate delivery to a live Pi session through an extension
channel, with no fallback when that channel is unavailable.

Pi 1.8.0 loads an extension inside the Pi process; an extension can call `pi.sendUserMessage(message, { deliverAs:
"steer" })`, which accepts a message into the current turn. That is the only supported mid-turn hook. The channel must
therefore be a Pi extension, not a second RPC connection and not a parser of Pi's terminal output.

The repository evaluated the options named by the issue:

- **`agit` (`@einsia/agent-git`, MIT)** installs a Pi extension and has a local-socket daemon, but its pinned release
  does not expose a `steer` command or a loopback steer endpoint. Its extension settles sessions; it does not accept
  an instruction to put into a live turn.
- **Steermate (Apache-2.0)** has the right extension-side primitive, but it is release-ready and unpublished. Its
  daemon is enabled, shared, and paired through interactive `/steermate` commands, and its browser protocol is not a
  headless, pinned package API. Installing it from a source checkout would make the agent image depend on an
  interactive setup step rather than a tested extension contract.
- **`pi-remote` variants** expose a daemon, but their control surface is a browser/session app, not a small
  authenticated call that the Supervisor can make per instruction.

The issue's own instruction is to choose and record the decision. This ADR chooses a **first-party, pinned extension
package** at [`images/agent-pi/extensions/forge-fleet-steer`](../../images/agent-pi/extensions/forge-fleet-steer). It is
Apache-2.0, the repository's license, contains no copied third-party code, and therefore adds no redistribution
notice. `agit` (MIT) and Steermate (Apache-2.0) remain compatible reference implementations; the image does not
redistribute either.

## Decision

### Immediate steering is an opt-in, per-session capability

`Supervisor:Runtime:Steering:Enabled` defaults to false. When it is false the adapter keeps ADR-0041's queue-only
contract. When it is true the adapter first requires the pinned package to exist, resolves `Steering:Endpoint` to a
loopback `http(s)` URL with an explicit port, requires a well-formed attempt steer key, writes that key to a `0600`
file in the session's existing `0700` agent directory, and starts Pi with the package loaded by an explicit `-e`
path. A missing package leaves the session queue-only before a key file or channel environment exists; the adapter
does not probe a listener that Pi never loaded. The package is installed in the image at
`/opt/forge-fleet/pi/extensions/forge-fleet-steer`, owned by root and not writable by the agent.

The extension receives three non-secret values in its environment: `FORGEFLEET_STEER_PORT`,
`FORGEFLEET_STEER_KEY_FILE`, and `FORGEFLEET_STEER_KEY_HEADER` (from `Steering:KeyHeader`). It reads the key file
once, unlinks it, and serves only `GET /healthz` and `POST /steer` on `127.0.0.1`. The raw key is never in the image, `models.json`, an event, an audit row, or a log line. It is not placed
in an environment value, because a command the model runs inherits that environment.

Pi loads extensions before it answers the `get_state` handshake. After that handshake the adapter checks that the
extension consumed the key file: if the file is still present, no extension read it, so the adapter deletes the file
before the initial prompt so an agent tool cannot read it, and never probes. If the file was consumed, the adapter
calls the health endpoint with the key after the prompt. Only a `200` with `{"ok":true}` marks the session as
immediately steerable. A missing package, a bind failure, an unconsumed key file, a timeout, an unreachable port, or a
wrong key leaves the session **queue-only**; it does not fail the run. The adapter's `Capabilities` and the returned
`RuntimeSession.Capabilities` report this live per-session result, not a constant.

### The key is minted with the attempt credential and never persisted

The Control Plane mints a fresh `SteerKey` when it grants a lease. The key travels in the claim response beside the
attempt token (`LeaseResponse.SteerKey`), then through `WorkerLease` and `AgentRunAssignment` to `AgentTask.SteerKey`.
No database row stores it: the lease is data and the raw value exists only in the response that created it and in the
Supervisor's memory. A re-claim mints a new key, and a failed claim never carries the old one. `ToString()` on the two
lease records and on `AgentTask` and `AgentRunAssignment` prints only `steerKey=present|none`, matching ADR-0039's
redaction rule, so an accidental log or failed assertion cannot publish the raw value.

The adapter's key file is the same kind of short-lived credential as `models.json`: created at `0600` inside a `0700`
directory and removed with that directory on stop, exit, and failed start. The extension unlinks its copy as soon as
it reads it.

### Immediate is a loopback request; there is no stdin fallback and no queued substitute

`SteerAsync` with `DeliveryMode.Immediate` looks up the live session and its reachable channel. If either is absent it
returns `Rejected` with `RuntimeErrorCodes.UnsupportedDeliveryMode`; an unreachable channel after a session starts
returns `Failed` with `AdapterUnavailable`. It never sends Pi's RPC `steer` command and never turns the instruction into
an `Enqueue`.

The Supervisor carries the attempt key it received from the lease on each `AgentInstruction`, so the adapter can
present it unchanged. `PiSteerChannel` compares that presented key with this session's key in constant time before
creating an HTTP request; a missing or wrong value is `Rejected` with the permanent `RuntimeErrorCodes.SteerKeyRejected`
and the extension receives no request at all. The extension repeats the comparison because it is the process that can
act on the message. A wrong key at startup also makes the health check answer `401`, which leaves the session
queue-only. A bad credential is not retried or downgraded to the queue.

A `POST /steer` is acknowledged only after `pi.sendUserMessage(..., { deliverAs: "steer" })` returns. The adapter then
reports `Applied`, which means the instruction was accepted for the current turn, not that the agent complied. A
non-2xx answer, a malformed acknowledgement, a transport failure, or a timeout is `Failed`; the timeout detail says the
instruction may already have been accepted. No path falls back to the queue.

### One extension and one key file per session; the endpoint is loopback-only

The extension binds the configured port. If another session in the same container already holds it, the new
extension's health check fails and that session is queue-only; Pi is not crashed by a bind error. The deployment
topology assumed by ADR-0041 is one Supervisor process per attempt Pod, so the configured port is not a shared global.
If several steerable sessions must coexist later, per-session ports are a separate change; the key remains
per-session either way.

The adapter refuses a non-loopback endpoint and an endpoint using a default port before launch. A key sent over a
network boundary would turn a local extension credential into a remote one, and a non-root agent image cannot bind
port 80 or 443. The extension is loaded with `-e` rather than discovered from a project `.pi` directory, so
`--no-approve` and `defaultProjectTrust=never` still keep a cloned repository's extensions from executing.

## Consequences

- [§16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) no longer describes Pi as unconditionally
  queue-only. [§27](../../SPEC.md#27-contract-status) records the extension channel and the lease's steer key, but
  keeps mid-turn steering `PoC required`: the adapter is implemented and tested against a loopback stub, not against a
  running Kubernetes deployment with a real provider.
- [ADR-0041](0041-pi-rpc-runtime-adapter.md)'s queue-only decision is **superseded in part**: its queue mapping,
  disposition check, process lifecycle, and event relay remain current; its refusal of `Immediate` now applies only
  when the extension channel is absent or unreachable.
- The image carries one more pinned artifact. `scripts/m0/verify-agent-image.sh` asserts its `1.0.0` package version,
  parses `index.js`, and checks that the package is root-owned, has no symlinks, and no file or directory is writable
  by the agent, beside the existing `pi --version` assertion.
- The Control Plane's lease response gains a credential-shaped field. It is not stored in a row, is redacted from
  record rendering, and is re-minted on every claim.
- A real-provider mid-turn steer is still not demonstrated, so [issue #117](https://github.com/forge-fleet/forge-fleet/issues/117)
  tracks the Kubernetes deployment evidence; issue #110 closes with the adapter and image work. The tests drive a
  loopback extension stub and a scripted Pi, proving the HTTP path, extension key refusal, capability change,
  no-stdin rule, and no-fallback rule. The nightly real-Pi smoke remains the place to prove a provider-side turn
  while a tool is executing.

## Verification

`dotnet test ForgeFleet.sln`, with these tests failing without the change:

- `Immediate_WhenTheExtensionIsReachable_IsAppliedThroughTheChannel_AndNeverReachesStdin` starts a loopback extension
  stub, observes `-e` and the non-secret environment values, asserts `session.Capabilities` and
  `runtime.Capabilities` advertise Immediate, sends one `Immediate`, asserts the stub saw `POST /steer` with the
  attempt key and body, and asserts Pi's stdin command count did not change.
- `Immediate_WithANonDefaultKeyHeader_PassesTheHeaderToTheExtension` configures a different `Steering:KeyHeader`,
  observes that value in Pi's environment, and delivers through an extension stub that accepts only that header. The
  image probe starts the real package with the same variable and asserts `/healthz` answers `200` for it and `401`
  for the default, so a hardcoded package header cannot silently leave the session queue-only.
- `Immediate_WhenTheExtensionIsUnreachable_IsRejected_AndNeverFallsBackToStdin` starts with no listener, observes the
  session is queue-only, and asserts a `Rejected`/`UnsupportedDeliveryMode` answer with no stdin write.
- `Immediate_WhenTheExtensionRefuses_Fails_AndNeverFallsBackToStdin` makes `/steer` answer `500`, observes `Failed` and
  no stdin write.
- `Immediate_WithAWrongDeliveredSteerKey_IsRefusedBeforeTheExtensionReceivesARequest` starts a reachable session,
  clears the health-check log, and sends an `Immediate` whose instruction carries a different key. It asserts
  `Rejected`/`SteerKeyRejected`, an empty extension request log, and no stdin write.
  `Immediate_WithAMissingDeliveredSteerKey_IsRefusedBeforeTheExtensionReceivesARequest` does the same with no key on
  the instruction. `Immediate_WhenTheExtensionRejectsTheAttemptKey_LeavesTheSessionQueueOnly_AndSendsNoSteerRequest`
  covers a key the extension rejects at startup: the health check answers `401`, the session stays queue-only, and
  `Immediate` is rejected with no `/steer` request. `Immediate_WithAMissingSteerKey_LeavesTheSessionQueueOnly_AndRefusesWithoutARequest`
  covers a task that carries no key at all, which creates no channel and therefore sends no request.
- `Immediate_WhenTheExtensionPackageIsMissing_IsQueueOnlyEvenIfAListenerAnswers` puts the channel endpoint in front of
  a listener but points `ExtensionPath` at a missing package: no key file is written, none of the channel
  environment variables is exported, `-e` is absent, and the listener sees nothing.
  `Immediate_WhenTheExtensionDoesNotConsumeTheKeyFile_LeavesTheSessionQueueOnly_AndDoesNotProbe` gives Pi a valid
  package path but a Pi that does not consume the key: the adapter deletes the file before the prompt and the
  reachable listener still sees no request.
- `SteerKeyTests` pins the 43-character base64url shape and uniqueness.
  `SupervisorRuntimeOptionsTests` binds the `Steering` section and `SteerTimeout`.
  `TheSteerKey_ReachesTheAdapter_AsTheExtensionChannelCredential` and `A201_IsAcquired` prove the key crosses the
  Supervisor and lease-client boundaries.
- `Claim_MovesPendingToStarting_AdvancesTheEpoch_AndWritesOneEvent` and
  `ClaimMintsOrdinaryCredentialAndReclaimRevokesPreviousBeforeMintingAgain` assert the Control Plane mints a
  well-formed key on each claim and does not repeat it on a re-claim. `CredentialRecordRenderingTests` and
  `WorkerLeaseRenderingTests` assert neither lease record prints it; `RuntimeCredentialRenderingTests` covers
  `AgentTask` and `AgentRunAssignment`.
- `scripts/m0/verify-agent-image.sh` asserts the image's `@forge-fleet/pi-steer` package version equals the Dockerfile
  pin, `node --check` accepts `index.js`, every path is root-owned with no symlinks, and no file or directory is
  writable by uid 10001. It also keeps the existing no-secret scan, so the extension cannot carry a key into the image.
