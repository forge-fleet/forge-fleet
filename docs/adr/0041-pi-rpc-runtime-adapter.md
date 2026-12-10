# ADR-0041: The Pi RPC adapter is the first real runtime, with a per-session Gateway credential

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| **Spec**         | [§16.3 Steering modes](../../SPEC.md#163-steering-modes) · [§16.7 Supervisor and runtime adapter](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§21 Roadmap](../../SPEC.md#21-roadmap) · [§15 LLM Gateway](../../SPEC.md#15-llm-gateway-and-budget-accounting) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                                                                                      |
| **Related**      | [ADR-0029](0029-supervisor-fake-runtime-adapter.md) the Supervisor and its fake adapter · [ADR-0008](0008-attempt-scoped-llm-tokens.md) attempt-scoped tokens · [ADR-0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md) the Gateway as the attempt's peer · ADR-0006 the open Copilot SDK/CLI decision · [issue #94](https://github.com/forge-fleet/forge-fleet/issues/94)                                                                                                                                                                                                      |
| **Verification** | [PiRpcAgentRuntimeTests](../../tests/unit/ForgeFleet.Supervisor.Tests/PiRpcAgentRuntimeTests.cs) · [PiRpcJsonLineReaderTests](../../tests/unit/ForgeFleet.Supervisor.Tests/PiRpcJsonLineReaderTests.cs) · [SupervisorRuntimeOptionsTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorRuntimeOptionsTests.cs) · [FakeAgentRuntimeTests](../../tests/unit/ForgeFleet.Supervisor.Tests/FakeAgentRuntimeTests.cs) · [SupervisorLoopTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorLoopTests.cs) |

## Context

[ADR-0029](0029-supervisor-fake-runtime-adapter.md) composed the Supervisor around `IAgentRuntime` but shipped only
`FakeAgentRuntime`. That proved the contract — the fenced start report, capability refusal, command application, and the
honest `Applied` status — while making no model call. Issue
[#94](https://github.com/forge-fleet/forge-fleet/issues/94) requires a real adapter in the same composition, without
letting the Supervisor become a coding engine or giving the agent the upstream provider key. The issue calls this
decision ADR-0040, but that number now belongs to the Gateway decision ([ADR-0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md));
this is the next free number. The Pi version is pinned by [the agent image Dockerfile](../../images/agent-pi/Dockerfile) at 1.8.0,
the same version the scripted executable imitates.

Three implementation choices were not derivable from the contract:

1. **Where does the child process work, and what happens when no workspace is known?**
2. **How does Pi authenticate to the Gateway, and where does the attempt token live?**
3. **Which capability claims can the adapter make, and how are process and protocol failures made honest?**

## Decision

### Pi is selected explicitly; there is no fallback to the fake

`Supervisor:Runtime:Adapter` accepts the names registered in `SupervisorRuntimeAdapterCatalog`: today `Fake` and `Pi`,
with `PiRpc` as an alias. `SupervisorRuntimeOptions.Bind` normalizes through that catalog and throws on anything else
before the host starts. `Fake` remains the local-development default, but a host configured for Pi is never silently
downgraded to the fake: that would report a runtime contract while running no engine. `Program` asks the catalog for
the selected implementation type; it has no adapter-specific branch, so adding an engine is one descriptor plus its
`IAgentRuntime`, not another composition edit. The protocol settings are `WorkspacePath`, `GatewayBaseUrl`, `Provider`,
`Model`, `Executable`, `StartTimeout`, and `ShutdownGrace`; the image's provider id is the default and the model is
explicit because the Gateway exposes no catalogue.

### The workspace is the task's, else the configuration's; neither is a refusal

`AgentTask.WorkspacePath` was added for this adapter. The task value wins over `Supervisor:Runtime:WorkspacePath`. If
both are absent or the resolved directory does not exist, `StartAsync` throws `PiRpcStartException` with
`RuntimeErrorCodes.AdapterUnavailable` before `Process.Start`. It never inherits the Supervisor's working directory: a
run that believes it is editing one checkout while the agent edits another is worse than a refused start.

The same pre-spawn gate refuses a missing attempt token, a missing or non-http(s) Gateway URL, and a missing model. Each
refusal is visible to `AgentSupervisor`, which turns it into a fenced refused start report rather than a session.

### The attempt token is the only credential in a per-session `models.json`

For each session the adapter creates a `Directory.CreateTempSubdirectory` directory, sets it to `0700`, and writes
`models.json` there with `0600` (where the platform supports Unix modes). The file declares one
`openai-completions` provider whose `baseUrl` is `Supervisor:Runtime:GatewayBaseUrl`, whose model id is the configured
one, and whose `apiKey` is the attempt token. `PI_CODING_AGENT_DIR` points the child at that directory.

The upstream provider key is never an option, never written, and never passed to the child. Known ambient provider-key
environment variables (`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `GEMINI_API_KEY`, `PI_API_KEY`) are removed from the
child's environment. The directory is removed on `StopSessionAsync` and on every failed start, so a stopped or refused
session leaves no token-bearing file behind. This is the implementation of LLM-01 at the adapter boundary; the token
remains attempt-scoped and the Gateway still enforces its own limits.

### Pi is queue-only, and a disposition is not upgraded

The adapter advertises `SupportsQueueing`, `SupportsAbortTurn`, and `SupportsStructuredEvents`, and does not advertise
immediate steering, session resume, safe pause, or token usage. `SteerAsync` checks the shared
`RuntimeCapabilities.Supports` predicate first: `Immediate` and `RestartFromCheckpoint` return `Rejected` with
`RuntimeErrorCodes.UnsupportedDeliveryMode` and write nothing to stdin. For `Enqueue`, the adapter sends Pi's `steer`
command and returns `Applied` only when Pi's response reports `data.disposition == "queued"`. A response of `handled`
is not queued and is reported as a failure, because claiming otherwise would be the silent substitution §16.3 forbids.

`AbortTurnAsync` sends `abort` and returns `RuntimeAbort.Stopped`, whose type cannot claim the provider stopped billing.
`GetStatusAsync` sends `get_state` and maps `isStreaming` to a running status; once the process has exited it reports
`Finished` instead of throwing. Pi records are relayed as `RuntimeEventSource.Agent`, never re-labelled as Supervisor
observations.

### The session table is process state, not cross-instance request state

The Supervisor is a single-run process in the attempt's Pod, not a load-balanced service. The adapter maps a session id
to the child process it owns, and a process handle cannot be persisted; losing that map means losing the ability to
steer or stop the process. The table is therefore scoped to the attempt and is not a substitute for the durable run
ledger, which stays in PostgreSQL. It is guarded by one lock rather than a concurrent container so no other request
path can observe a half-attached session.

### JSONL framing is byte-based, and the process tree is reaped

A generic line reader is not correct for Pi's JSONL protocol: U+2028 and U+2029 are valid inside JSON strings and a
record may arrive across reads. `PiRpcJsonLineReader` splits only on LF, strips an optional preceding CR, and reassembles
records across arbitrary reads. A malformed record ends the pending requests rather than being ignored as a partial
command.

`StopSessionAsync` closes stdin, waits `ShutdownGrace`, then calls `Process.Kill(entireProcessTree: true)` if the
process is still alive. It waits for the stdout and stderr pumps, removes the agent directory, and disposes the process.
The stop test gives the scripted Pi a grandchild and observes that it is gone, so a clean parent exit cannot stand in
for a reaped tree.

### What this is not

- **Not a real-provider proof.** The protocol is tested against a scripted executable; one opt-in test runs a real Pi
  through a local Gateway when the operator supplies the endpoint, model, and attempt token. Provider streaming,
  steering during a tool call, and usage accounting remain unverified until that run is recorded.
- **Not a Copilot adapter.** ADR-0006 remains open.
- **Not image wiring.** `images/agent-pi-dotnet` still does not start this Supervisor; the adapter is composed by the
  Supervisor host, and a Job-side composition is a separate change.
- **Not pause, resume, or checkpoint.** Those capabilities stay unadvertised and platform-owned.

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves the `IAgentRuntime` row from a fake-only PoC to a config-selected real
  adapter and records that the Pi adapter consumes the attempt token only through `models.json`.
- [§16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) no longer presents Copilot as the only engine,
  and [§21](../../SPEC.md#21-roadmap) records Pi as shipping with the vertical slice rather than after it.
- `AgentTask.WorkspacePath` is an optional field carried from the Supervisor to the adapter; no persistence row gains a
  workspace path.
- The Supervisor's dependency surface is unchanged: still no Kubernetes client, no Job, and no mutual-TLS channel.
- A configured Pi host without a workspace, token, Gateway URL, or model fails at start and reports the refusal; it does
  not idle or run in the process's own directory.

## Verification

`dotnet test ForgeFleet.sln`, with these tests failing without the change:

- `PiRpcAgentRuntimeTests.Start_SpawnsPiWithTheProtocolArguments_...` observes the exact arguments, the task working
  directory, the `0700` agent directory, and a `models.json` that contains the attempt token and the Gateway URL but no
  provider-key variable name.
- `Start_WithoutAWorkspace_...`, `Start_WithoutAnAttemptToken_...`, and `AStartTimeout_...` assert the refusal code and
  that no process or token-bearing directory is left behind.
- `Enqueue_IsAppliedOnlyWhenPiReportsQueued_...` proves an `Immediate` steer never reaches stdin and a `handled`
  disposition is not reported as `Applied`.
- `Stop_RemovesTheTokenBearingDirectory_AndKillsTheProcessTree` reads the grandchild pid and polls until it disappears.
- `GetStatus_ReportsFinishedInsteadOfThrowing_AfterPiExits` and `Events_AreRelayedAsAgentSourcedPiEvents` cover the
  status and event paths.
- `PiRpcJsonLineReaderTests` covers U+2028/U+2029, a record split across reads, and CRLF stripping;
  `SupervisorRuntimeOptionsTests` covers the section, the default, and the unknown-adapter refusal.
- The opt-in `RealPi_CompletesAPromptThroughTheGateway_WhenTheOptInIsSet` is skipped unless `FORGEFLEET_REAL_PI=1` and
  the Gateway endpoint, model, and attempt token are supplied.
