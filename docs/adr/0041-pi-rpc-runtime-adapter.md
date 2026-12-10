# ADR-0041: The Pi RPC adapter is the first real runtime, with a per-session Gateway credential

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope); superseded in part by [ADR-0043](0043-pi-immediate-steering-extension-channel.md)                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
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
`Model`, `Executable`, `StartTimeout`, `CommandTimeout`, `ShutdownGrace`, and `MaxRecordBytes`; the image's provider id is the default and
the model is explicit because the Gateway exposes no catalogue. A command timeout is separate from a start timeout
because a slow command may already have reached Pi, so its result is reported as indeterminate rather than refused.

### The workspace is the task's when present, else the configuration's; neither is a refusal

`AgentTask.WorkspacePath` is accepted for this adapter, and the task value wins over
`Supervisor:Runtime:WorkspacePath`. No run assignment or worker lease carries a workspace path yet, so the configured
value is today's only production producer and the task field is an extension point rather than a shipped data flow.
If both are absent or the resolved directory does not exist, `StartAsync` throws `PiRpcStartException` with
`RuntimeErrorCodes.AdapterUnavailable` before `Process.Start`. It never inherits the Supervisor's working directory: a
run that believes it is editing one checkout while the agent edits another is worse than a refused start.

The same pre-spawn gate refuses a missing attempt token, a missing or non-http(s) Gateway URL, and a missing model. Each
refusal is visible to `AgentSupervisor`, which turns it into a fenced refused start report rather than a session.

### The attempt token is the only credential in a per-session `models.json`

For each session the adapter creates a directory with Unix mode `0700` in one `mkdir` rather than narrowing it
afterwards, and writes `models.json` there with `0600` (where the platform supports Unix modes). The file declares one
`openai-completions` provider whose `baseUrl` is `Supervisor:Runtime:GatewayBaseUrl`, whose model id is the configured
one, and whose `apiKey` is the attempt token. `PI_CODING_AGENT_DIR` points the child at that directory.

The upstream provider key is never an option, never written, and never passed to the child. An inherited environment is
not a credential boundary, so the child does not inherit one: only a fixed non-credential allowlist (`PATH`, `HOME`,
`TMPDIR`, `TMP`, `TEMP`, `LANG`, `LC_ALL`, `TERM`, and the Windows equivalents) crosses the boundary. A provider key
under a name this list has never heard of is removed with everything else, rather than surviving because the blocklist
did not know it. The directory is removed on `StopSessionAsync`, on an observed process exit, and on every failed
start, so a stopped, finished, or refused session leaves no token-bearing file behind. This is the implementation of
LLM-01 at the adapter boundary; the token remains attempt-scoped and the Gateway still enforces its own limits.

### ~~Pi is queue-only~~ (superseded in part by ADR-0043), and a disposition is not upgraded

The adapter advertises `SupportsQueueing`, `SupportsAbortTurn`, and `SupportsStructuredEvents`, and does not advertise
session resume, safe pause, or token usage. Immediate steering is now a live extension capability rather than a
constant refusal; see [ADR-0043](0043-pi-immediate-steering-extension-channel.md). The queued path and the disposition
check below remain current. `SteerAsync` checks the shared
`RuntimeCapabilities.Supports` predicate first: `Immediate` and `RestartFromCheckpoint` return `Rejected` with
`RuntimeErrorCodes.UnsupportedDeliveryMode` and write nothing to stdin. For `Enqueue`, the adapter sends Pi's `steer`
command and returns `Applied` only when Pi's response reports `data.disposition == "queued"`. A response of `handled`
is not queued and is reported as a failure, because claiming otherwise would be the silent substitution §16.3 forbids.

`AbortTurnAsync` sends `abort` and returns `RuntimeAbort.Stopped`, whose type cannot claim the provider stopped billing.
`GetStatusAsync` sends `get_state` and maps `isStreaming` to a running status; a missing boolean is reported as an
unknown state rather than an idle run. Once the process has exited it reports `Finished` with `SessionKnown=true`, and
an id the adapter never held reports `SessionKnown=false`, so a typo and a finished session are not the same answer.
Pi records are relayed as `RuntimeEventSource.Agent`, never re-labelled as Supervisor observations. The live relay is
bounded: once 1024 records are buffered the oldest is dropped and the drop is counted and logged. No production consumer
reads the relay yet, so the alternative — unbounded buffering — would grow on the hot stream; wiring it into the durable
event log is a separate change. When a session finishes, the relay channel is not retained. Instead, the history keeps a
copied tail of at most 256 events, trimmed toward 2 Mi characters of payload with the newest event always kept. That lets a
consumer that subscribes after an explicit stop or an exit drain something rather than an empty stream that is
indistinguishable from an unknown id, without 64 finished sessions each pinning a 1024-record channel for the life of
the process. Each record is also bounded: `MaxRecordBytes` defaults to 16 MiB, and a record over it is discarded through
its LF with a warning rather than ending the session. Pi 1.8.0 truncates ordinary tool output to 50 KB, but inline image
blocks and extension payloads are not covered by that limit, so the bound is a memory guard an operator can raise, not a
claim about Pi's protocol.

An exit is also a lifecycle event for the adapter: the session leaves the live table, the process handle is disposed
after the pumps end, the token-bearing directory is removed, pending replies fail, and the event channel completes. A
bounded history of finished ids lets a late status still say `Finished` rather than `unknown` and keeps the copied event
tail reachable, while neither the table nor the process handles grow with each exit. The tail is snapshotted again after
the pumps stop, so records drained while the exit handler is racing the pump are not discarded with the channel. A stdout pump that ends while the
session is still live is treated the same way as an exit: the adapter kills the process tree, runs the same cleanup,
and records a finished session, because a session whose only input stream is gone would otherwise look `Running` while
every later command merely times out. `StopSessionAsync` closes stdin, waits `ShutdownGrace`, then kills the tree. The
scripted Pi records whether it exited on stdin close before a kill, so the graceful path is observed rather than
inferred. An exit is an adapter-session fact, not a run-completion command: the platform's reconciler owns ending a
run that has left `Starting`, and the adapter does not invent a run transition from a child process leaving. A command
addressed to the finished session is refused, and a `RequestStatus` for an unknown id is a refusal rather than an
"applied" observation of nothing.

### No runtime base class; composition happens at the interface and inside the adapter

`IAgentRuntime` is the seam, and `SupervisorRuntimeAdapterCatalog` is the single composition point. A new engine is a
new implementation plus one descriptor; it does not inherit a `RuntimeBase` that would make Pi's child-process and
JSONL assumptions part of every engine. Copilot's SDK/CLI surface is still an open decision ([ADR-0006](0006-copilot-runtime-decision.md)),
so a base class now would either predict the wrong shape or force Pi's mechanics on it.

Inside the Pi adapter, the same rule applies one level down: `PiSession` holds one session's process, event relay,
pending replies, and one idempotent cleanup; `PiSessionRegistry` owns the live/finished tables; `PiRpcConnection` owns
the JSONL transport and request/response correlation; `PiSessionReaper` owns stop, exit reaping, and cleanup;
`PiSessionConfiguration`, `PiAgentDirectory`, `PiLaunch`, and `PiTransportFactory` own launch validation, the credential
directory, the launch arguments, and transport selection; `PiRpcJsonLineReader` owns framing. `PiRpcAgentRuntime` maps `IAgentRuntime` operations onto those
collaborators and remains the only public adapter type; `PiRpcJsonLineReader` and `PiRpcRecordTooLargeException` stay
public only because the framing tests construct them directly. The other pieces stay internal to Pi until a second
implementation needs them. Extracting a shared process runtime before that would be speculative, and the duplication it would remove does
not exist yet.

### The session table is process state, not cross-instance request state

The Supervisor is a single-run process in the attempt's Pod, not a load-balanced service. The adapter maps a session id
to the child process it owns, and a process handle cannot be persisted; losing that map means losing the ability to
steer or stop the process. The table is therefore scoped to the attempt and is not a substitute for the durable run
ledger, which stays in PostgreSQL. It is guarded by one lock rather than a concurrent container so no other request
path can observe a half-attached session.

### JSONL framing is byte-based, and the process tree is reaped

A generic line reader is not correct for Pi's JSONL protocol: U+2028 and U+2029 are valid inside JSON strings and a
record may arrive across reads. `PiRpcJsonLineReader` splits only on LF, strips an optional preceding CR, and reassembles
records across arbitrary reads. Framing is stateless — the reader has already consumed a record through its LF before
the parser sees it — so a malformed record is logged, counted, and dropped while the pump continues with the next one.
Only a dead stream (EOF, read error, or cancellation) ends the session; a response lost to a dropped record already
times out with the honest indeterminate result, so killing the process tree adds no diagnostic value. A record over the
configurable bound is handled the same way: discarded through its LF, then the pump continues. One large tool or image
payload therefore does not turn into a dead relay. The reader stops accumulating at the bound and discards the rest of
that record.

`StopSessionAsync` closes stdin, waits `ShutdownGrace`, then calls `Process.Kill(entireProcessTree: true)` if the
process is still alive. The post-kill wait has its own ceiling, and a kill that does not take logs the pid so an
operator can find the orphan; a stuck process cannot hold the stop forever. It waits for the stdout and stderr pumps,
removes the agent directory, and disposes the process. The stop test gives the scripted Pi a grandchild and observes
that it is gone, so a clean parent exit cannot stand in for a reaped tree; a second test observes the graceful marker
Pi writes only when stdin close was enough, with a grace long enough not to depend on runner scheduling.

### What this is not

- **Not a real-provider proof.** The protocol is tested against a scripted executable; the opt-in test runs real Pi
  1.8.0 through a one-completion OpenAI-compatible stub ([`stub-openai-gateway.py`](../../scripts/ci/stub-openai-gateway.py))
  in the nightly/manual [Real Pi smoke](../../.github/workflows/real-pi-smoke.yml) job. That proves the adapter's
  `models.json` shape, the `/v1/chat/completions` request, the assistant text, and an `agent_end`, with no provider key.
  The stub rejects a wrong path, a missing or wrong attempt token, and an unparsable body, and the job asserts that a
  completion was actually served. It does not prove provider streaming, steering during a tool call, or usage
  accounting against the real LLM Gateway; those stay follow-ups.
- **Not a Copilot adapter.** ADR-0006 remains open.
- **Not image wiring.** `images/agent-pi-dotnet` still does not start this Supervisor; the adapter is composed by the
  Supervisor host, and a Job-side composition is a separate change.
- **Not pause, resume, or checkpoint.** Those capabilities stay unadvertised and platform-owned.

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves the `IAgentRuntime` row from a fake-only PoC to a config-selected real
  adapter and records that the Pi adapter consumes the attempt token only through `models.json`.
- [§16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) no longer presents Copilot as the only engine,
  and [§21](../../SPEC.md#21-roadmap) records Pi as shipping with the vertical slice rather than after it.
- `AgentTask.WorkspacePath` is an optional extension point, not a shipped data flow: no run assignment or worker lease
  produces it, so the configured workspace is the current producer; no persistence row gains a workspace path.
- The Supervisor's dependency surface is unchanged: still no Kubernetes client, no Job, and no mutual-TLS channel.
- A configured Pi host without a workspace, token, Gateway URL, or model fails at start and reports the refusal; it does
  not idle or run in the process's own directory.

## Verification

`dotnet test ForgeFleet.sln`, with these tests failing without the change:

- `PiRpcAgentRuntimeTests.Start_SpawnsPiWithTheProtocolArguments_...` observes the exact arguments, the task working
  directory, the `0700` agent directory, and a `models.json` that contains the attempt token and the Gateway URL but no
  provider-key variable name.
- `Start_GivesTheChildOnlyTheAllowlistedEnvironment_...` sets a secret in the test process and reads the child's
  environment back, proving an allowlist rather than a blocklist.
- `Start_WhenTheHandshakeHasNoStateFields_...` refuses a success envelope that carries no `sessionId` or
  `isStreaming`.
- `Start_WithoutAWorkspace_...`, `Start_WithoutAnAttemptToken_...`, and `AStartTimeout_...` assert the refusal code and
  that no process or token-bearing directory is left behind.
- `Enqueue_IsAppliedOnlyWhenPiReportsQueued_...` proves an `Immediate` steer never reaches stdin and a `handled`
  disposition is not reported as `Applied`.
- `Stop_RemovesTheTokenBearingDirectory_AndKillsTheProcessTree` reads the grandchild pid and polls until it disappears;
  `Stop_ClosesStdinAndLetsPiExitGracefullyBeforeKillingIt` observes Pi's graceful marker.
- `GetStatus_ReportsFinishedInsteadOfThrowing_AfterPiExits`, `GetStatus_DistinguishesAnUnknownSessionFromAFinishedOne`,
  `Events_AreRelayedAsAgentSourcedPiEvents`, `Events_AfterAnExplicitStop_KeepOnlyTheBoundedRetainedTail`,
  `Events_AfterAnExplicitStop_ReturnTheBufferedTail`, and `Events_AfterTheSessionExits_ReturnTheBufferedTail` cover the
  status and event paths, including the 256-event retention cap.
- `AMalformedRecord_IsDropped_AndTheSessionStaysLive` emits a malformed record mid-session, observes the pending command
  time out honestly, and then proves the process tree and status are still live; `ARecordOverTheConfiguredBound_IsDropped_AndTheSessionStaysLive`
  proves one oversized record is dropped and the next command still succeeds.
- `ADeadStdoutPump_EndsTheSessionAsFinished_AndKillsTheProcessTree` closes the child's stdout while it is still
  running, pins the pump-failure path through `ReapFailedAsync` without deadlocking on the pump, and observes the
  finished history, the reaped grandchild, and the removed agent directory.
- `PiRpcJsonLineReaderTests` covers U+2028/U+2029, a record split across reads, CRLF stripping, an oversized record that
  is skipped before the next record is read, and an unterminated oversized record discarded to end of stream;
  `SupervisorRuntimeOptionsTests` covers the section, the defaults, and the unknown-adapter refusal.
- The opt-in `RealPi_CompletesAPromptThroughTheGateway_WhenTheOptInIsSet` is skipped unless `FORGEFLEET_REAL_PI=1` and
  the Gateway endpoint, model, and attempt token are supplied. A local run on 2026-12-10 with Pi 1.8.0 and
  `scripts/ci/stub-openai-gateway.py` passed in 299 ms; the strict stub observed `POST /v1/chat/completions` with the
  configured model and a valid attempt token, and served one completion. The same command runs in
  `.github/workflows/real-pi-smoke.yml`.
