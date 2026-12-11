# Forge Fleet

**Technical Specification**

Self-hosted, Kubernetes-native platform for autonomous software engineering teams, with controlled execution environments, model budgets, and human oversight.

|             |                                                       |
| ----------- | ----------------------------------------------------- |
| **Version** | 0.1 (draft for review)                                |
| **Date**    | 2026-11-30                                            |
| **Status**  | Requirements draft, not a validated implementation    |
| **Name**    | Forge Fleet is a working title, not trademark-checked |

---

## 0. About this document

This document specifies the product and technical requirements, architecture, security model, acceptance criteria, roadmap, and delivery approach for Forge Fleet. It is organized requirements-first.

Requirement identifiers (`LLM-0x`, `SEC-0x`, `AC-xx`, `LC-xx`) are stable and cited across sections.

**Normative keywords.** MUST / SHOULD / MAY denote mandatory, recommended, and optional requirements respectively.

**Status of contracts.** The platforms this document builds on — Kubernetes, BuildKit, K3s, GitHub, and Ollama — are real and are used as they exist upstream; their behavior is not redefined here. Everything Forge Fleet defines itself is a *designed* contract until implemented. The per-contract state is tracked once, in [§27](#27-contract-status).

**What this document is not.** It is not a security audit. Limit values and timelines are initial hypotheses to be tested.

---

## Contents

| Part                                 | Sections                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| ------------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **I — Product**                      | [1 Positioning](#1-positioning) · [2 Users](#2-users) · [3 Required properties](#3-required-properties) · [4 Out of scope](#4-out-of-scope) · [5 Core value scenario](#5-core-value-scenario)                                                                                                                                                                                                                                                                                          |
| **II — Architecture**                | [6 System context](#6-system-context) · [7 Deployment topology and sizing](#7-deployment-topology-and-sizing) · [8 Trust boundaries](#8-trust-boundaries)                                                                                                                                                                                                                                                                                                                              |
| **III — Domain model and contracts** | [9 Roles and authorization](#9-roles-and-authorization) · [10 Data model](#10-data-model) · [11 State machines and invariants](#11-state-machines-and-invariants) · [12 Configuration contracts](#12-configuration-contracts)                                                                                                                                                                                                                                                          |
| **IV — Execution subsystems**        | [13 Build, services, and deployment](#13-build-services-and-deployment) · [14 Registry, browser, and artifacts](#14-registry-browser-and-artifacts) · [15 LLM Gateway and budget accounting](#15-llm-gateway-and-budget-accounting) · [16 Agent lifecycle and steering](#16-agent-lifecycle-management-and-human-in-the-loop-steering) · [17 Security and managed egress](#17-security-and-managed-egress) · [18 Egress profiles and credentials](#18-egress-profiles-and-credentials) |
| **V — Quality**                      | [19 Reliability, data, and operations](#19-reliability-data-and-operations) · [20 Acceptance criteria](#20-acceptance-criteria)                                                                                                                                                                                                                                                                                                                                                        |
| **VI — Delivery**                    | [21 Roadmap](#21-roadmap) · [22 Repository layout and engineering approach](#22-repository-layout-and-engineering-approach)                                                                                                                                                                                                                                                                                                                                                            |
| **VII — Appendix**                   | [23 Prior art and reuse](#23-prior-art-and-reuse) · [24 Open source and licensing](#24-open-source-and-licensing) · [25 Open decisions and ADR backlog](#25-open-decisions-and-adr-backlog) · [26 Sources](#26-sources) · [27 Contract status](#27-contract-status)                                                                                                                                                                                                                    |

---

# Part I — Product

## 1. Positioning

Forge Fleet is a managed execution environment for autonomous software engineering. The model is **Bring Your Own Agent, Bring Your Own Model, Bring Your Own Kubernetes**. Control over execution stays with the infrastructure owner.

This is not another coding agent. It is a control plane that runs existing agents on Kubernetes and governs their developer tooling, network access, credentials, builds, tests, and lifecycle.

Models may be cloud-hosted. Self-hosted does not imply offline operation or the absence of code transmission to a model provider.

## 2. Users

| Segment                   | Job / value                                                                    |
| ------------------------- | ------------------------------------------------------------------------------ |
| Solopreneur / developer   | Run several tasks in parallel; adjust requirements via Telegram and GitHub.    |
| Platform / DevEx engineer | Standardize sandboxes, test environments, budgets, and egress.                 |
| Small team                | Obtain reviewable PRs and evidence without giving agents administrator rights. |
| Enterprise                | SSO, audit, policy integration, and dedicated worker pools.                    |

## 3. Required properties

- The control plane's language (.NET) is independent of the project language and the agent image.
- Every agent work attempt has a bounded workspace, bounded authority, a bounded lifetime, and an LLM budget.
- GitHub is the canonical source of code and requirements; PostgreSQL holds execution state and the event log.
- The owner decides on merge and production deployment. The platform must not be able to change its own trust boundaries.
- Installation is reproducible on Kubernetes, both locally and on a standalone server. AMD64 and ARM64 are equal, verifiable targets.

## 4. Out of scope

- Arbitrary Helm charts supplied by an agent. Resources are created from fixed platform templates only ([§12.2](#122-workspace-api-v1)).
- General Docker Compose or arbitrary Docker API compatibility ([§14.3](#143-artifacts-and-compatibility)).
- Automatic merge. Only the owner merges ([§3](#3-required-properties), [§9](#9-roles-and-authorization)).
- An IDE. Agents work through the repository and the workspace CLI.
- Production deployment. The platform prepares and verifies; it never ships to production.

No guarantee is offered against all kernel escapes or against leaks through explicitly permitted resources.

## 5. Core value scenario

A task moves through the platform in the steps below. Each step names its actor, what it produces, and whether it blocks on a human.

1. **Intake.** The owner creates a task from a Telegram message or a GitHub issue. The source text is stored as untrusted input and the task is created in `Proposed` at revision 1. No work starts at this point.

2. **Plan.** The PM role reads the repository and the issue, then writes a plan: affected areas, target branch, proposed acceptance criteria, and the builds and tests it expects to need. The plan is attached to the task as a new revision.

3. **Requirements approval.** This gate is conditional, and the condition is mechanical: if the plan *adds or changes* acceptance criteria relative to the issue, the task stays in `Proposed` until the owner approves that revision. If the plan only restates the issue, the gate is skipped and the task advances automatically. Approval is recorded against a specific revision number, so it cannot be reused after the requirements change.

4. **Scheduling.** The scheduler matches the task's `AgentDefinition` to a worker pool, requires the worker to hold a valid lease, and drives the task `Ready → Running`. A worker that cannot acquire the lease leaves the task queued; nothing is assigned optimistically.

5. **Development attempt.** A Dev run is provisioned in a fresh namespace with its own credential scope, workspace, deadline, and token budget. The agent works on the assigned feature branch and reaches build, test services, and logs only through the Workspace API. It cannot exceed the attempt's limits or reach another task's resources.

6. **Pull request.** On completion the agent pushes the branch and opens a PR referencing the task and attempt. The PR is the durable output; the Pod is not, and nothing downstream depends on it surviving.

7. **QA verification.** QA starts a separate attempt against the exact commit SHA from the PR, with its own credentials and workspace. It does not reuse the Dev environment. The verdict is bound to that SHA, so a force-push or new commit invalidates it rather than silently inheriting the old result.

8. **Report and decision.** The platform assembles the report from independently observed data: diff summary, build and test results, QA verdict, denied egress attempts, token usage, and artifact references. The owner reviews it and either merges the PR or returns the task with comments. Only the owner merges.

9. **Revision loop.** A returned task or a changed requirement creates a new task revision. Attempts running against the previous revision are cancelled or marked `superseded`, and their artifacts are retained for comparison.

10. **Cleanup.** After a terminal outcome the platform revokes credentials, deletes the namespace and child workloads, applies retention to artifacts, and reclaims registry images that no build or deployment still references.

Telegram and GitHub are interchangeable entry points for steps 1 and 8, not parallel control paths: both resolve to the same authenticated actor and the same task revision. Neither channel is trusted to authorize anything on its own ([§9.1](#91-command-authorization-and-precedence)).

---

# Part II — Architecture

## 6. System context

The system spans two hosts and one Kubernetes cluster. Nothing below is a second cluster: the cloud host is plain .NET processes plus a database, and everything Kubernetes-related lives in the single K3s cluster on the Linux VM ([§7](#7-deployment-topology-and-sizing)).

### 6.1. What runs where

```mermaid
flowchart TB
    subgraph CLOUD["Cloud host — trusted · not Kubernetes"]
        direction TB
        CP["Control API + Scheduler<br/>ASP.NET Core"]
        PG[("PostgreSQL<br/>state · events")]
        TG["Telegram adapter"]
        BRK["Credential Broker<br/>GitHub App tokens"]
        LLMG["LLM Gateway<br/>budget · reservations · audit"]
        CP --- PG
        CP --- TG
        CP --- BRK
        CP --- LLMG
    end

    subgraph K3S["Linux VM — one K3s cluster"]
        direction TB
        subgraph PLAT["namespace: platform — trusted"]
            direction LR
            WC["Worker Controller"]
            WAPI["Workspace API"]
            PXY["Egress Gateway<br/>enforcing proxy"]
            REG[("Registry<br/>Distribution + PVC")]
            ART[("Artifact store")]
        end
        subgraph WSA["namespace: ws-per-attempt — untrusted · one per attempt"]
            direction LR
            SUP["Agent Supervisor"]
            JOB["Agent Job<br/>Copilot CLI · gh · git · shell"]
            BLD["Builder Job<br/>BuildKit, one-shot"]
            SVC["App · DB · cache<br/>from fixed templates"]
            BRW["Browser / QA Job"]
        end
    end

    WC -. "outbound mTLS control channel<br/>the only inter-host path" .-> CP
```

The dotted edge is the only path between hosts: the worker opens it outbound. The cloud never calls into the cluster, and no port is published from the cluster to the internet.

### 6.2. What talks to what

```mermaid
flowchart LR
    OWN["Owner / PM — Telegram or GitHub"]
    GH["GitHub"]

    subgraph C2["Cloud host"]
        CP2["Control API"]
        LLMG2["LLM Gateway"]
    end

    subgraph K2["K3s cluster"]
        WC2["Worker Controller"]
        WAPI2["Workspace API"]
        PXY2["Egress Gateway"]
        AGT["Agent Pod"]
        K8S["Kubernetes API"]
        CKPT["Checkpoint Job"]
    end

    OWN -->|"1 HTTPS"| CP2
    GH <-->|"2 webhooks / API"| CP2
    WC2 -->|"3 mTLS, outbound"| CP2
    WC2 -->|"4 service account"| K8S
    WAPI2 -->|"5 service account"| K8S
    AGT -->|"6 scoped token"| WAPI2
    AGT -->|"7 attempt token"| LLMG2
    AGT -->|"8 mandatory proxy"| PXY2
    PXY2 -->|"9 allowlisted domains"| GH
    WC2 -->|"10 run-scoped"| CKPT
    CKPT -->|"11 scoped token"| GH
```

| #   | Path                                                | Transport / auth                                      | Trust direction                                            |
| --- | --------------------------------------------------- | ----------------------------------------------------- | ---------------------------------------------------------- |
| 1   | Owner → Control API                                 | HTTPS, user session or Telegram numeric ID            | Authenticates the human; the message text is not authority |
| 2   | GitHub ↔ Control API                                | Webhooks in, GitHub App API out                       | Inbound payloads are untrusted input                       |
| 3   | Worker Controller → Control API                     | Outbound-initiated mTLS or HTTPS; long poll or stream | Worker is trusted, but the cloud never dials in            |
| 4   | Worker Controller → Kubernetes API                  | Service account with namespace-scoped RBAC            | Creates and deletes attempt namespaces only                |
| 5   | Workspace API → Kubernetes API                      | Service account, fixed templates                      | Cannot accept an arbitrary PodSpec                         |
| 6   | Agent Pod → Workspace API                           | Attempt-scoped token, epoch check                     | Agent is untrusted; every call is authorized server-side   |
| 7   | Agent Pod → LLM Gateway                             | Attempt-scoped opaque token                           | Gateway enforces budget and allowlist outside the agent    |
| 8   | Agent Pod → Egress Gateway                          | Mandatory HTTP(S) proxy, no direct route              | Default deny; the only path to the internet                |
| 9   | Egress Gateway → GitHub and other allowlisted hosts | Domain ACL, CONNECT inspection, no direct IP          | Per-profile allowlist, audited                             |
| 10  | Worker Controller → Checkpoint Job                  | Kubernetes Job creation, run-scoped credentials       | Runs only after all untrusted writers stop                 |
| 11  | Checkpoint Job → GitHub                             | Separate scoped token                                 | Publishes only permitted content                           |

Two rules the diagram encodes:

- **Nothing in `ws-per-attempt` talks to the cloud host directly.** The agent reaches the LLM Gateway and nothing else in the cloud box; it cannot reach the Control API or PostgreSQL.
- **Every route out of the cluster passes the Egress Gateway**, except the worker's own control connection and the Gateway's own upstream call.

### 6.3. Components

| Component               | Runs in          | Responsibility                                                                                                                                                   |
| ----------------------- | ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Control API / scheduler | Cloud            | Projects, tasks, policies, approvals, leases, events. ASP.NET Core, PostgreSQL, EF Core.                                                                         |
| Telegram adapter        | Cloud            | Resolves a message sender to a trusted numeric ID; never grants authority from message text.                                                                     |
| Credential Broker       | Cloud            | Mints short-lived, scope-limited GitHub App tokens and attempt credentials.                                                                                      |
| LLM Gateway / Broker    | Cloud            | Scoped credentials, model selection, quota, streaming, audit. Provider keys live only here.                                                                      |
| Worker Controller       | `platform`       | Outbound control connection, local reconciliation, Kubernetes API, cancellation and cleanup.                                                                     |
| Workspace API + CLI     | `platform`       | Typed operations for build, deploy, service, browser, logs. No arbitrary PodSpec.                                                                                |
| Egress Gateway          | `platform`       | Enforced proxy, domain ACLs, address denials, decision log.                                                                                                      |
| Registry / artifacts    | `platform`       | OCI Distribution, TLS, PVC. Contexts, reports, screenshots, and logs under retention. Runs as `platform-registry` within the platform namespace group.           |
| Agent Supervisor        | `ws-per-attempt` | Its own image, run as a sidecar in the Pod ([ADR-0044](docs/adr/0044-supervisor-is-a-separate-image.md)). Untrusted for enforcement ([§8](#8-trust-boundaries)). |
| Agent images            | `ws-per-attempt` | Copilot CLI, `gh`, `git`, shell, workspace CLI, language SDKs. No Docker socket, no kubeconfig.                                                                  |
| Checkpoint Job          | `ws-per-attempt` | Trusted image, read-only workspace mount, no repository code execution.                                                                                          |

## 7. Deployment topology and sizing

Deployment consists of two primary .NET processes (cloud and worker). The gateway is split into its own trust domain when required.

Reference single-host profile: a Linux VM or bare-metal host with 32 GB RAM, 8 vCPU, and 100 GB of disk. This is the smallest configuration expected to meet the [§19.1](#191-non-functional-targets-mvp-goals) target of two concurrent Dev attempts plus one PM/QA attempt, and to run the control plane and platform services alongside them. It is a starting point for sizing, not a minimum requirement: measure with a load test before committing to hardware, and scale the worker host independently of the cloud host.

Any Linux distribution supported by Kubernetes works as the worker host. AMD64 and ARM64 are both supported and treated as equal targets; neither is the primary platform. The control plane is portable .NET and runs on either, or on a different machine entirely.

The cloud server is weaker; its CPU/RAM/disk are unknown. Run a load test before purchasing resources.

**Services are stateless.** Every service MUST be able to run as several instances behind a load balancer: no request may depend on which instance served it or on an earlier request having reached the same one. Request state, counters, and ledgers MUST live in PostgreSQL, and each read-modify-write MUST be one transaction with the row locked. An in-process cache is acceptable only when it is derivable from the database and its loss changes no decision.

## 8. Trust boundaries

| Component         | Responsibility                                                    | Trust                         |
| ----------------- | ----------------------------------------------------------------- | ----------------------------- |
| Control Plane     | Authorization, commands, state machine, policy, audit             | Trusted                       |
| LLM Gateway       | Budget accounting, reservations, request denial, token revocation | Trusted                       |
| Worker Controller | Reconciliation, Kubernetes lifecycle, checkpoint, cleanup         | Trusted                       |
| Agent Supervisor  | Runtime adapter, instruction delivery, local events               | Untrusted for enforcement     |
| Copilot / shell   | Task execution                                                    | Untrusted                     |
| Checkpoint Job    | Saving data without executing repository code                     | Trusted code, untrusted input |

The Supervisor runs inside the Agent Pod, so its messages and acknowledgements cannot prove policy compliance. Limits, credential revocation, Pod shutdown, and verification of GitHub results are performed outside the agent. The Supervisor receives no kubeconfig, no provider keys, and no authority over other agents.

Threat model: the agent, generated code, Dockerfiles, dependencies, and the browser can execute arbitrary code and attempt to bypass restrictions. The VM is the outer barrier between the operator's host and untrusted workloads; namespaces and the rootless runtime are not a boundary against hostile public tenants. [§17](#17-security-and-managed-egress) turns this into concrete controls.

---

# Part III — Domain model and contracts

## 9. Roles and authorization

| Role      | Capabilities / prohibitions                                                                                        |
| --------- | ------------------------------------------------------------------------------------------------------------------ |
| Owner     | Configures projects, domains, budgets, approvals. Sole initiator of merges into `main`.                            |
| PM        | Reads code, maintains issues, proposes tasks and acceptance criteria. Cannot change infrastructure policy.         |
| Developer | Works on a feature branch, runs builds and tests, creates PRs. Receives no production secrets.                     |
| QA        | Independent attempt against an exact commit/digest; tests, review, evidence. Cannot modify the developer's branch. |
| Worker    | Executes only issued leases; creates resources from fixed templates. Cannot manage global policy.                  |

### 9.1. Command authorization and precedence

A human operator may issue commands within their own project. A PM agent may amend only assigned tasks and request status within delegated authority.

Raising a budget, changing security policy, and forced operations each require a separate capability. Automatic policies may initiate finalization and shutdown. **An agent cannot raise its own limits.**

Conflict precedence, highest first:

1. `Kill` and security revocation
2. System finalization
3. Authorized cancellation and human instructions
4. PM instructions

Once a run enters `Finalizing`, ordinary steering commands are rejected. Source and priority are assigned by the server from the authenticated identity and are never taken at face value from client-supplied JSON.

## 10. Data model

Platform entities: `Project`, `RepositoryBinding`, `AgentDefinition`, `Task`, `TaskRevision`, `Attempt`, `Lease`, `Worker`, `Workspace`, `ServiceInstance`, `Build`, `Deployment`, `Artifact`, `CredentialGrant`, `EgressProfile`, `ModelProfile`, `UsageReservation`, `AuditEvent`, `Approval`.

All resources are bound to `projectId` and `attemptId`. Use optimistic concurrency, unique keys, and a transactional event log for commands and events.

**Identifiers this platform mints are integer keys; identifiers it does not mint stay text.** `ProjectId`,
`TaskId`, and `RunId` are database-generated `bigint` identities because this repository assigns their
values and only ever compares them; intake (`POST /v1/projects/{projectId}/tasks`, [§12.3](#123-control-plane-api--agent-runs))
is what mints a `TaskId`, so it is a key rather than an external name. `AttemptId` and `AgentId` remain text
because they are **external identities**: `AttemptId` is the correlation key the LLM Gateway mints and
stores as the grant ledger key ([§15.1](#151-functional-requirements)), and `AgentId` names an
`AgentDefinition` CRD ([§12.1](#121-agent-definition-proposed-crd--json)). `agent_runs.TaskId` is that
minted `bigint`, and its composite foreign key to `(TaskId, RequirementsRevision)` is what binds a run to
the immutable revision it executes; the run snapshots that revision's instruction, repository URL, and
branch rather than reading the task's current revision later. Converting an external identity to an
integer would invent a second mapping and break the cross-service key it already is, for no gain:
PostgreSQL indexes a bounded `varchar` and a `bigint` with the same B-tree, so the choice is about
ownership, not speed.

Agent lifecycle entities:

| Entity          | Key fields                                                                                                        |
| --------------- | ----------------------------------------------------------------------------------------------------------------- |
| Task            | TaskId, ProjectId, State, CreatedAt, UpdatedAt (its current revision is the highest `TaskRevision` for it)        |
| TaskRevision    | TaskId, RequirementsRevision, Instruction, RepositoryUrl, Branch, CreatedAt                                       |
| AgentRun        | RunId, TaskId, AgentId, AttemptId, WorkspaceId, RuntimeSessionId, State, Version, Deadline, LeaseEpoch            |
| AgentCommand    | CommandId, RunId, Sequence, Type, Payload, ActorId, IdempotencyKey, CreatedAt, ExpiresAt, ExpectedVersion         |
| CommandDelivery | CommandId, Status, Attempt, DeliveredAt, AcknowledgedAt, Result, ErrorCode                                        |
| RunBudget       | InputLimit, OutputLimit, RequestLimit, ReservedFinalizationBudget, ActualUsage, OutstandingReservations           |
| Checkpoint      | CheckpointId, RunId, AttemptId, CommitSha, ArtifactRef, ContentHash, CreatedAt, Completeness                      |
| AgentEvent      | EventId, RunId, Sequence, Type, Source, OccurredAt, Payload                                                       |
| Worker          | WorkerId, RegisteredAt, LastHeartbeatAt, State (`Ready`/`Draining`/`Unready`), Capabilities, EgressPolicyRevision |

A `Task` is the versioned work item intake records: its instruction and repository binding live in
`TaskRevision`, keyed by `(TaskId, RequirementsRevision)` so a revision is immutable and a changed
instruction is a new row at the next number; the current revision is the highest number for the task. A
single Task may have multiple Runs/Attempts. Each attempt receives a separate credential scope. Command and event history is stored outside the Pod. Secrets and raw sensitive prompt data must not enter the audit log.

**A persistence row never crosses a service boundary.** Every store interface returns a domain type
(`AgentRun`, `Project`, `AgentEvent`, or a purpose-built result), never the class EF maps to a table.
Mapping happens at the store's edge, in both directions: a row becomes a domain value on read, and a
domain value becomes a row on write. A caller that received the row would depend on the schema — its
column names, its nullable columns, its version token — so a migration or a column rename would ripple
into endpoints and handlers. The one place a row may appear is inside the store and its own private
helpers; `Persisted*`/`*Record` classes are an implementation detail of the persistence layer. SPEC §10,
[ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md).

**Types are part of the schema contract, not a detail.** A key is `bigint` when this platform mints it
and `varchar(…200)` when it is an external identity, and the migration, the EF property, the domain
value, and the wire shape all agree because a mismatch is a silent conversion at a boundary that nobody
tests. A foreign key is declared when a child row cannot outlive its parent, and a filtered or composite
index is declared when a query depends on its uniqueness or its ordering — an index is a correctness
guarantee for the concurrency rules in [§11.3](#113-leases-and-fencing) and [§16.4](#164-delivery-and-reconciliation),
not a performance hint. Dropping or reshaping a column in a migration must recreate the indexes and
constraints that referenced it, and a migration that adds a required column must backfill first rather
than fail on a populated table.

## 11. State machines and invariants

### 11.1. Task, Attempt, Workspace

```
Task:      Proposed -> Ready -> Running -> Review -> Done
           Review -> Ready              (rework after review)
           Proposed | Ready | Running -> Cancelled | Superseded
Attempt:   Queued -> Leased -> Provisioning -> Running
           -> Succeeded | Failed | Cancelled | Expired
Workspace: Creating -> Ready -> Deleting -> Deleted
           Creating | Ready -> Failed
```

`Superseded` is a terminal Task state for a task that a different work item replaced before completion — an
explicit decision by an authorized actor, distinct from `Cancelled` (the work is not wanted) and from an
ordinary revision append, which replaces the current requirements without changing the task's state: a
task keeps its identity and history across revisions, so appending one is not supersession.

### 11.2. AgentRun

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Starting
    Starting --> Pending: Lease expired or released before any work
    Starting --> Running
    Starting --> Terminating: Cancel / startup failure
    Running --> Pausing: Pause
    Pausing --> Paused: Safe point confirmed
    Pausing --> Terminating: Deadline / Kill
    Paused --> Running: Resume
    Running --> Finalizing: Complete / soft limit / Cancel
    Paused --> Finalizing: Finalize / Cancel
    Finalizing --> Finished: Complete reported
    Finalizing --> Terminating: Done / grace expired
    Running --> Terminating: Hard limit / Kill
    Paused --> Terminating: Hard limit / Kill
    Terminating --> Checkpointing: Workspace available
    Terminating --> Finished: No checkpoint possible
    Checkpointing --> Finished: Saved / failed / timeout
    Finished --> [*]
```

Terminal outcome is stored separately from state: `Completed`, `BudgetExceeded`, `Cancelled`, `Killed`, `Failed`, `Lost`. `CleanupStatus` is also a separate field: `Pending`, `InProgress`, `Succeeded`, `Failed`. This lets the platform record that work finished even when namespace deletion needs retries.

A run that finishes its work does not wait for its deadline. The Supervisor sends a fenced finish report when its adapter's session ends; the Control Plane moves the run `Running → Finalizing → Finished` with the reported `Completed`/`Failed` outcome and appends `RunFinished` in the same transaction. The report is the Supervisor's claim, while the state change is the platform's: a run in `Pending`, `Starting`, `Terminating`, or already `Finished`, or one whose outcome an operator already decided (`Killed`/`Cancelled`), refuses it, and a repeat of the report that finished the run is an idempotent no-op rather than a second event ([§12.3](#123-control-plane-api--agent-runs), [ADR-0023](docs/adr/0023-durable-agent-event-log.md)). A successful finish also withdraws the attempt's LLM credential before commit, so a `Finished` run cannot keep spending with a token the platform has ended ([§15.2](#152-gateway-musts-lifecycle-accounting), [ADR-0026](docs/adr/0026-attempt-credentials-and-finalization-scope.md)).

`Starting --> Pending` exists for one case and must not be used for another: a run whose lease expired or was released while it was still `Starting` never began work, so the next claim reuses the same run at a higher fencing epoch rather than spending the attempt on a run that never ran ([§11.3](#113-leases-and-fencing), [ADR-0021](docs/adr/0021-lease-lifecycle-and-expiry.md)). A run that has left `Starting` is never moved back: it may have done work, so ending it is the reconciler's decision, not a lease's.

### 11.3. Leases and fencing

A lease carries `attemptId`, `workerId`, fencing epoch, and expiry. A heartbeat extends the lease for the owning worker only. Late results from an older epoch are rejected.

If the worker host goes offline, the task returns to the queue after lease expiry, and a new run receives a new namespace. A run whose lease lapses while it is still `Starting` never began work, so it returns to `Pending` and the same run is claimed again at a higher epoch; a run that has left `Starting` is ended by the reconciler rather than requeued ([§11.2](#112-agentrun)).

GitHub operations are idempotent per task/attempt and branch; state is verified before any retry. **Exactly-once for external side effects is not promised.**

### 11.4. Message trust

Messages between agents flow through the orchestrator as typed events, never as direct Telegram token exchange. Issue text, PR text, web pages, tool output, and agent messages are all treated as untrusted data.

## 12. Configuration contracts

### 12.1. Agent definition (proposed CRD / JSON)

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: AgentDefinition
metadata:
  name: dotnet-developer
spec:
  role: developer
  runtime: copilot-cli
  image: agent-dotnet@sha256:<digest>
  workerPool: local-linux
  network:
    egressProfiles: [dotnet-developer]
    allowTemporaryAccessRequests: true
    requireHumanApproval: true
  modelProfile: ollama-coding
  resources: { cpu: "2", memory: 4Gi }
  limits: { durationMinutes: 90, maxBuilds: 10 }
  permissions: [repo.read, branch.write, pr.create, workspace.use]
```

The `AgentDefinition`, `EgressProfile`, and `ServiceTemplate` CRDs are our own schemas, not Kubernetes standards, and every Forge Fleet resource uses the `forgefleet.io` API group so there is one group rather than one per subsystem. The cloud holds desired state and revision; the worker applies a controlled copy.

**CRDs are adopted.** The policy catalogue — egress profiles and the lifecycle policies of [§16.9](#169-declarative-policy) — is declarative, versioned, and reviewed like any other manifest, so it is declared as `forgefleet.io/v1alpha1` objects rather than held in an application database that a reviewer cannot diff. The profile catalogue lives under `deploy/egress-profiles/` and its schema is `deploy/crds/egressprofile.yaml`. Profile *assignments* remain Control Plane state, never catalogued in Git: a running agent's grant must change without a commit. See [egress profiles](docs/egress-profiles.md) for the model and [§18](#18-egress-profiles-and-credentials) for the enforcement summary. The GitOps controller that reconciles these objects is [ADR-0013](docs/adr/0013-argocd-gitops.md).

There is one source of truth; conflicting manual edits are rejected or explicitly imported.

### 12.2. Workspace API v1

| Operation                           | Request / result                                                          |
| ----------------------------------- | ------------------------------------------------------------------------- |
| `POST /workspaces/{id}/services`    | type, version, name, parameters; returns operationId, host/port.          |
| `POST /workspaces/{id}/builds`      | context artifact ID, Dockerfile, target, platform, args; returns buildId. |
| `POST /workspaces/{id}/deployments` | buildId, name, port, healthPath, bindings; returns deploymentId.          |
| `GET /operations/{id}`              | State, progress, error code, references.                                  |
| `GET /workspaces/{id}/logs/{name}`  | Bounded log stream; cursor, tail, max bytes.                              |
| `POST /workspaces/{id}/browser`     | Profile, operationId, endpoint.                                           |
| `DELETE /workspaces/{id}`           | Idempotent deletion, operationId.                                         |

All endpoints require TLS, a scoped token, ownership derived from identity, attempt-epoch validation, rate limiting, and an idempotency key for mutations. Long-running operations return `202` plus an `operationId`; the CLI's `--wait` polls or subscribes via SSE.

`400/403/409/429` return stable error codes. `--json` provides the machine contract. The agent does not choose its namespace, registry destination, service account, or security context.

### 12.3. Control Plane API — agent runs

Send an instruction:

```http
POST /v1/agent-runs/42/commands
Authorization: Bearer <operator-token>
Idempotency-Key: steer-task42-003
Content-Type: application/json
```

```json
{
  "type": "Steer",
  "delivery": "Immediate",
  "message": "Use PostgreSQL instead of SQLite. Preserve completed tests.",
  "expectedRunVersion": 12
}
```

Response `202 Accepted`:

```json
{
  "commandId": 103,
  "runId": 42,
  "status": "Accepted",
  "sequence": 8
}
```

`Accepted` means only that the command was persisted, not that it was executed. Delivery statuses: `Accepted`, `Delivered`, `Acknowledged`, `Applied`, `Rejected`, `Expired`, `Failed`. `Applied` means the adapter confirmed applying the instruction — not proof that the agent complied.

Finalization:

```json
{
  "type": "Finalize",
  "reason": "TokenBudgetSoftLimit",
  "gracePeriodSeconds": 120,
  "actions": ["SaveCheckpoint", "CommitChanges", "PushBranch", "PublishGitHubComment", "ReportStatus"]
}
```

Finalization parameters are constrained by server policy. The operation does not permit arbitrary shell commands with Controller privileges.

**The console signs in with configured credentials, not a pasted token.** `POST /v1/auth/login`
takes `{ username, password }` and returns a project-scoped JWT: the configured credential supplies the
`sub`, `project`, and `capabilities` claims, and the request cannot name any of them. The token is signed
with the Development issuer's key and expires after `ControlPlane:Auth:Lifetime`; an invalid username or
password is `401`, and an install with login disabled is `503` rather than accepting any caller. The SPA
holds the token in memory only, keeps no long-lived secret in `localStorage`, and returns to sign-in on a
`401`. The production issuer remains deferred ([ADR-0003](docs/adr/0003-development-jwt-authentication.md)).

**Task intake records untrusted input and schedules nothing.** `POST /v1/projects/{projectId}/tasks` takes
`{ instruction, repositoryUrl, branch }`, stores the instruction verbatim as untrusted data, and returns
`201` with the task in `Proposed` at `RequirementsRevision = 1`; the task id, state, and revision number are
the server's assignment, so a body that states one is an unknown field and therefore a `400`. The Control
Plane never executes, parses, or interprets the instruction ([§11.4](#114-message-trust)), and no run is
created or claimed by intake. A task is project-scoped like a run ([ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md)),
so a task in another project is `404` for its read and its revisions. Creating a task and appending a
revision are both gated by the `tasks` capability, because both write the requirements an agent will be
given; a missing one is `403` and an audited refusal ([ADR-0031](docs/adr/0031-capabilities-as-authorization-policies.md),
[ADR-0034](docs/adr/0034-durable-audit-trail.md)). A revision is immutable: appending a changed instruction
is a new row at the next number, and the current revision is the highest number for the task.

**Run creation names the task revision it executes.** `POST /v1/agent-runs` takes
`{ taskId, requirementsRevision, agentId, attemptId }` plus the optional deadline form; the run id and
the rest of its state are still the server's assignment, and the four binding fields are required rather
than inferred from the task's current row. The revision must be the task's current revision: the create
binds the run to that exact revision and moves a `Proposed` task to `Ready` in the same transaction,
while a task already `Ready` keeps its state because it may be running a later revision. The run snapshots
the revision's repository URL, branch, and instruction at creation, so appending a later revision never
changes an existing run. A revision the task has moved past is `409` with
`reason: RequirementsRevisionSuperseded`; a revision the task never had, including a future number, is
`404` with `reason: RequirementsRevisionNotFound`; and a revision that already has a run is `409` with
`reason: TaskRevisionAlreadyHasRun`. A refused create writes no run and does not change the task.

**Run creation is idempotent per attempt.** `POST /v1/agent-runs` carries `Idempotency-Key` and an attempt has at most one run. A retry with the same key, task, and agent returns the original run with `200`, or `409` if that run is already past its deadline — a run's lifetime does not restart, so an expired run is reported rather than revived; a create for an attempt that already has a run is `409`, even under a fresh key, because a client that lost its key has still spent the attempt. The server assigns `RunId`, the initial `Pending` state, version, and lease epoch; none of them is expressible in the body, and an unknown field is a `400` rather than being ignored. Creation only persists — assigning a lease and starting the run is the Worker's job ([§11.3](#113-leases-and-fencing)).

**A run is bound to the caller's project, and every operator read is scoped by it.** The authenticated
token names one project it may act in, and the server derives the run's `ProjectId` from that identity
— never from the body, where a `projectId` is an unknown field and therefore a `400`. A token that
names no project, more than one, or a project the caller does not own is refused `403` rather than
defaulted into some project. A run in another project is `404` — never `403`, because `403` would
confirm the id exists — for the run, its events, an inspection of one of its commands, and a command
submitted to it ([ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md)).

Additional endpoints:

| Endpoint                                       | Purpose                                                      |
| ---------------------------------------------- | ------------------------------------------------------------ |
| `POST /v1/projects`                            | Create a project the caller owns; `201`                      |
| `POST /v1/projects/{projectId}/tasks`          | Create a task with its instruction; `201` in `Proposed`      |
| `GET /v1/projects/{projectId}/tasks`           | The project's tasks as summaries, cursor-paged               |
| `GET /v1/tasks/{taskId}`                       | One task and its current requirements revision               |
| `POST /v1/tasks/{taskId}/revisions`            | Append a revision; `200` at the next number                  |
| `POST /v1/agent-runs`                          | Create one run for an attempt; `201`, replay `200`, `409`    |
| `GET /v1/agent-runs`                           | The caller's project's runs, filtered and cursor-paged       |
| `GET /v1/agent-runs/{id}`                      | State, budget, deadline, capabilities                        |
| `GET /v1/agent-runs/{id}/commands`             | Commands with delivery status, filtered and cursor-paged     |
| `GET /v1/agent-runs/{id}/commands/{commandId}` | Command status                                               |
| `GET /v1/agent-runs/{id}/events`               | History or SSE with cursor                                   |
| `GET /v1/agent-runs/{id}/checkpoints`          | Available checkpoints                                        |
| `POST /v1/agent-runs/{id}/commands`            | Single control entry point                                   |
| `GET /v1/agent-runs/{id}/command-permissions`  | Which commands are allowed now, and which need confirmation  |
| `GET /v1/audit-events`                         | The caller's project's authorization decisions, cursor-paged |

Errors: `401/403` (auth), `404` (run not accessible), `409` (state/version conflict), `422` (unsupported capability), `429` (command rate limit).

**Every capability refusal is audited, and so is every allow that persists a change.** A capability
refusal is `403` **and** a durable `AuditEvent` row, because [LC-08](#202-lifecycle-lc) requires both; the
row is committed on its own, since the handler it refused never ran and there is no change to roll back
with, and it is written with a server-side bound rather than the request's cancellation so the caller
cannot suppress the record of its own refusal by disconnecting. This holds for the command gate and for a
capability-gated read such as the worker registry, because a `403` with no row is exactly the gap
[LC-08](#202-lifecycle-lc) exists to close. A `403` that is not a capability decision — [ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md)'s
project-claim refusal — is not an `LC-08` audit row. An allow that mutates state writes its row **in the same transaction as the mutation**, so an
attempted change that never landed leaves no row claiming it was permitted. An allow that persists no
change writes **no** row: a capability-gated read, a command replayed from a stored idempotency key, and
a command the applier answers `409` with changed nothing to join, and no row claims otherwise. The row
names the actor, the capability, the verdict, the target's identity (`RunId`/`AttemptId`), a reason, and
the instant — and never a task, an agent, or a payload, because a refusal may name a run in another
project whose content the caller may not read.
`GET /v1/audit-events` is scoped to the caller's project and cursor-paged. A literal collection
path is used so it does not shadow the `{id}` routes.

**A surface asks what it may offer instead of guessing.** `GET /v1/agent-runs/{id}/command-permissions`
returns every `AgentCommandType` — the eight actions of [§16.10](#1610-telegram-and-ui) and `Cancel` —
with an `allowed` verdict, the `reason` and `capability` of a refusal, and whether the command needs an
explicit confirmation. The verdict is the submit path's own: the same acceptance predicate and the same
closed transition table, in the submit path's order, so a missing capability is reported before a state
that would also refuse the command. A command type with no authorization policy is
`Refused(PolicyMissing)` and a type the caller lacks the capability for is `Refused(Capability)` naming
it, never absent from the list — the answer matches the `403` the same submission receives. The read is
project-scoped like inspection, so another project's run is `404`. `deliveryModes` reports `unknown`
with a reason and advertises no mode as supported until a runtime adapter's capabilities reach the
Control Plane ([§27](#27-contract-status)); `unknown` is never replaced by a default
([ADR-0035](docs/adr/0035-command-permission-read.md)). The literal `command-permissions` segment
follows the `{id}` parameter rather than preceding it, so it cannot shadow a run id.

**The command list reads the command table, and the delivery status is derived from the latest delivery
when one exists.** `GET /v1/agent-runs/{id}/commands` returns the commands submitted against one run,
oldest sequence first, filtered by `status` and paged by the per-run command `sequence` — the same dense,
unique cursor the event history uses ([ADR-0032](docs/adr/0032-run-list-cursor-paging.md)). No
`command_deliveries` row is written until a worker is first handed a command, so a list reading only
deliveries would omit every command not yet pulled: an accepted command that has not been pulled reports
`Accepted`, and one refused at submit reports the status its `commands` row was written with, because that
row is the only record of the decision; after a pull the same command reports `Delivered` with the epoch
that produced it
([ADR-0022](docs/adr/0022-command-delivery-pull.md), [ADR-0036](docs/adr/0036-command-list-delivery-status.md)).
The response is a summary — identity, type, mode, the delivery status, and its epoch — not the delivery row
or the command payload. The read is project-scoped like inspection, so another project's run is `404`, and
an unknown `status` is `400` rather than ignored ([§16.3](#163-steering-modes)).

The worker side of [§11.3](#113-leases-and-fencing) is the lease API. A lease is data: nothing is held
open between calls, and a worker that stops renewing loses the run when its lease expires.

| Endpoint                                                     | Purpose                                                              |
| ------------------------------------------------------------ | -------------------------------------------------------------------- |
| `POST /v1/workers/{workerId}/leases`                         | Claim one runnable run: `201` with the lease, or `204` for none      |
| `POST /v1/workers/{workerId}/leases/{leaseId}/heartbeat`     | Extend the lease for its owner at the current epoch; otherwise `409` |
| `DELETE /v1/workers/{workerId}/leases/{leaseId}?leaseEpoch=` | Release the lease: `204`, idempotent for the owner                   |
| `POST /v1/workers/{workerId}/runs/{runId}/started`           | The leaseholder reports the runtime up: `Starting → Running`; `200`, `409` |
| `POST /v1/workers/{workerId}/runs/{runId}/finished`          | The leaseholder reports the adapter's outcome: `Running → Finalizing → Finished`; `200`, `409` |

The `201` body carries the `leaseId`, `runId`, `attemptId`, `workerId`, `leaseEpoch`, `expiresAt`, and
`heartbeatAt`; the epoch is the fencing token every later call must present, and a call that omits it
is a `400` rather than defaulted. The path's `workerId` must be the caller's authenticated identity, so
one worker cannot act under another's name. A worker whose heartbeat is refused stops treating the run
as held and takes no further work until it can claim again.

**A worker registers before it is offered work.** Registration is what makes `Worker` (see [§10](#10-data-model))
a platform entity rather than a bearer token, and it is the record a lease claim is gated on.

| Endpoint                                | Purpose                                                                                         |
| --------------------------------------- | ----------------------------------------------------------------------------------------------- |
| `GET /v1/workers`                       | List registered workers with readiness at the read instant, filterable by `readiness`; `200`    |
| `PUT /v1/workers/{workerId}`            | Register or refresh: state (`Ready`/`Draining`) and capabilities. `201`, or `200` for a refresh |
| `POST /v1/workers/{workerId}/heartbeat` | Record liveness and return the assigned state: `200`, or `404` if unregistered                  |
| `DELETE /v1/workers/{workerId}`         | Deregister a drained worker: `204`, idempotent                                                  |

Registration is idempotent by `workerId`, so a restart refreshes the same worker rather than creating a
second one. The path's `workerId` must be the caller's authenticated identity, as for leases, and the body
never carries it. `Unready` is the platform's verdict and a worker may register only `Ready` or
`Draining`; a heartbeat records liveness and never clears either. A worker whose last heartbeat is older
than the configured timeout is not ready, and a claim from a worker that is unknown, `Draining`,
`Unready`, or stale is a `409` with a stable reason — never a silently served lease
([§19](#19-reliability-data-and-operations)).

**Listing the registry is a platform-wide read, not a project-scoped one.** A worker belongs to no
project, so `GET /v1/workers` takes no project and applies no project scope. It requires the `workers`
capability in addition to authentication: an unauthenticated caller is `401` and an authenticated caller
without the capability is `403`. Readiness is computed for each row at the request's instant by the same
predicate a claim refuses with, so the list never disagrees with a `409`; `?readiness=` narrows the list
to one verdict, and `NotRegistered` is refused as a filter because a worker the platform does not know is
not in the registry. No readiness value is stored, and a deregistered (tombstoned) worker is absent
([ADR-0033](docs/adr/0033-worker-list-is-a-platform-wide-read.md)).

---

# Part IV — Execution subsystems

## 13. Build, services, and deployment

### 13.1. CLI contract

```bash
workspace service add postgres --version 17 --name db --wait
workspace service add redis --version 7 --name cache --wait
workspace build --context . --dockerfile Dockerfile \
  --name app --target runtime --platform linux/amd64 --wait
workspace deploy --build build-008 --name app --port 8080 \
  --health-path /health --bind postgres=db --bind redis=cache --wait
curl http://app:8080/health
workspace logs app --tail 100
```

**Service add.** The Controller takes the template from the catalog, validates version and parameters, creates a Secret with temporary test credentials, a Deployment/StatefulSet, a PVC when needed, and a ClusterIP Service. It returns host/port and a permitted reference to the credentials. Arbitrary images and privileged manifests are not permitted. Postgres and Redis are the first catalog entries.

### 13.2. Build sequence

1. The CLI packages the selected context, honoring `.dockerignore` and additional exclusions. It checks size, path, and symlinks, and excludes `.git`, home directories, and secrets. The archive is uploaded via a one-time URL.
2. The trusted artifact store seals the object by SHA-256. The Controller stores the build record and permitted args. A mutable PVC is acceptable for an early PoC but does not demonstrate reproducibility.
3. The Controller creates a one-shot builder Job; the init/download stage receives only its own context; the sandbox executes the Dockerfile and may push only to the task's repository.
4. BuildKit exports the image to the registry plus metadata. The Controller verifies manifest/digest availability through the Registry API and stores the digest. It returns status, logs, and buildId.
5. Deploy by buildId: the Controller verifies ownership, digest, and platform, and generates a Deployment + ClusterIP with readiness, resources, and bindings. The kubelet pulls the image; the agent receives an internal URL.

```bash
buildctl-daemonless.sh build --frontend dockerfile.v0 \
  --local context=/context --local dockerfile=/context \
  --opt filename=Dockerfile --opt platform=<target-platform> \
  --output type=image,name=<scoped-registry-ref>,push=true \
  --metadata-file /results/metadata.json
```

BuildKit flags and entitlements are fixed by the Controller: no `network.host`, no `security.insecure`. Rootless BuildKit may require loosening the process sandbox [4]. If the safe profile does not work, provision a separate builder VM rather than silently enabling privileged mode.

## 14. Registry, browser, and artifacts

### 14.1. Internal registry

CNCF Distribution runs in the `platform-registry` namespace with TLS, a PVC (initially 30 GiB), and a scoped token service.

BuildKit receives push/pull for its own repo only; the kubelet gets a pull-only `imagePullSecret`. **The agent receives no registry credentials.**

`registry.lab.internal:5000` must resolve from both Pods and nodes; the node endpoint is not exposed to the WAN. `registries.yaml` on each K3s node contains the trusted CA and required mirror settings [5]:

```yaml
configs:
  "registry.lab.internal:5000":
    tls:
      ca_file: /etc/rancher/k3s/certs/registry-ca.crt
```

Deploy by digest only: `registry.lab.internal:5000/workspaces/<id>/app@sha256:<digest>`. Never use a shared mutable `latest`.

Registry cleanup removes expired manifests and runs safe GC that accounts for active builds/deployments, plus backup/restore and a reclaim policy. Final release images are published separately to GHCR where required.

### 14.2. Browser and testing

A Browser Pod runs Chromium/Playwright; the agent connects to a bounded endpoint via `workspace browser start`. Never expose browser secrets, and never publish CDP/WS externally.

The browser can access the test app, screenshots, DOM, console, and network events. External research requires a separate opt-in profile.

QA runs unit/integration/E2E and independent verification at a commit SHA; browser versions and client/server must be compatible. Playwright MCP is an optional adapter, not an MVP requirement.

### 14.3. Artifacts and compatibility

Artifacts include build context hash, commit SHA, image digest, test reports, screenshots, logs, policy revision, and model metadata. Limit size and retention; never store secrets in logs; restrict access to the project owner.

Docker Compose and Testcontainers workflows that expect a Docker API are not supported by a Kubernetes-native profile. Mounting a Docker socket or running privileged DinD inside the shared cluster is forbidden outright ([§17](#17-security-and-managed-egress), SEC-02); a project that needs them must supply its own isolated environment.

## 15. LLM Gateway and budget accounting

Copilot CLI is a ready-made agent engine. The .NET Copilot SDK is not required.

The Gateway exposes only the vetted wire APIs the CLI requires (OpenAI-compatible chat/responses or another adapter) and preserves original tool-call and streaming semantics. It forwards to a configured OpenAI-compatible provider — Ollama Cloud in the reference deployment, but the provider is an operational choice, not a platform concern. The Gateway is a metering and policy layer: it exists to attribute requests to a run, enforce budgets, and record cost. It does not host, serve, or size models.

BYOK is supported per GitHub documentation [1]; the specific unattended mode and authorization flow require a PoC, and the CLI must be confirmed available for both AMD64 and ARM64 images before either is claimed as supported.

### 15.1. Functional requirements

- **LLM-01.** Issue an opaque, short-lived token per attempt with a model allowlist, TTL, and request/concurrency caps. Never expose the upstream API key to the agent.
- **LLM-02.** Atomically reserve available budget before the request; constrain input and max output where the provider supports it. Account actual input/output and cached/reasoning tokens when available.
- **LLM-03.** When usage is missing, mark spend as estimated/unknown and hold the reservation conservatively. Notify at the soft limit; the hard limit forbids new calls and initiates Job shutdown.
- **LLM-04.** Stream cancellation and token revocation must work regardless of agent state. Dropping a connection does not guarantee the provider stops billing.
- **LLM-05.** Record request ID, model, usage, latency, status, and attempt ID — without prompt/response bodies by default. Block arbitrary upstream URLs, API paths, and gateway bypass.

Example policy:

```yaml
maxInputTokens: 500000
maxOutputTokens: 100000
maxRequests: 300
maxConcurrentRequests: 1
ttlMinutes: 90
onExhausted: revoke-and-cancel
```

Numbers are illustrative. Accounting includes context re-transmission; token count is not price, especially under subscription models. Provider-specific rates, limits, and metrics are required. Without reliable usage telemetry, no precise hard token cap is claimed.

### 15.2. Gateway MUSTs (lifecycle accounting)

- Track input/output tokens, requests, and concurrency separately.
- Reserve budget atomically before forwarding, including estimated input context and maximum generation.
- Prevent ordinary requests from consuming the finalization reserve.
- Reconcile actual usage with the reservation and return the unused remainder.
- Treat streaming, retries, cancellations, and unknown-usage requests conservatively.
- Enforce limits separately per run and per project.
- Reject new requests at the hard limit and revoke run-scoped credentials.

On transition to `Finalizing`, ordinary LLM access is replaced by a limited finalization scope that grants no budget beyond the overall hard limit. If the provider offers neither precise usage nor a guaranteed output cap, absolute external spend cannot be guaranteed — this must be reflected in metrics and documentation. Direct access to an external LLM is blocked by network policy.

## 16. Agent lifecycle management and human-in-the-loop steering

**Core principle.** Autonomy does not remove controllability; safety and preservation of available results must not depend on the model following instructions.

### 16.1. Goals and non-guarantees

- **MUST** deliver new instructions to a running agent and obtain confirmation of delivery.
- **MUST** manage soft and hard limits on time, tokens, requests, and resources.
- **MUST** support bounded-reserve finalization and an emergency checkpoint without an LLM.
- **MUST** guarantee command idempotency, audit, and recovery after Worker Controller disconnection.
- **MUST** guarantee forced termination regardless of agent behavior.
- **SHOULD** resume from a checkpoint, and from a saved session where the runtime permits.
- **MAY** support interactive intervention inside a running LLM turn if the runtime adapter confirms it.

Not guaranteed: instant modification of shell actions already executed; universal process-state recovery; push while GitHub is unavailable; guaranteed cessation of external LLM billing after HTTP cancellation.

### 16.2. Commands

| Command       | Semantics                                                                       |
| ------------- | ------------------------------------------------------------------------------- |
| Steer         | Change or extend instructions for the current task                              |
| Pause         | Request a safe stop of new actions; not an OS freeze                            |
| Resume        | Resume work or restore the session                                              |
| Checkpoint    | Save available intermediate state                                               |
| RequestStatus | Request a report and observable metrics                                         |
| ExtendBudget  | Authorized limit change at the Gateway                                          |
| Finalize      | Stop new work, save results, finish                                             |
| Cancel        | Cancel the task while preserving available progress, if policy allows           |
| Kill          | Immediate access revocation and forced termination, without waiting for the LLM |

### 16.3. Steering modes

- **Immediate** — deliver the instruction to the active session if the runtime supports mid-turn steering. A tool already started may complete before the instruction takes effect.
- **Enqueue** — queue the instruction until the next safe point or turn.
- **RestartFromCheckpoint** — interrupt current execution and start a new attempt with updated instructions and the available checkpoint.

If a mode is unsupported, the API MUST return an explicit capability error or propose an alternative mode. Silently substituting immediate with enqueue is not permitted.

### 16.4. Delivery and reconciliation

1. The Control Plane checks access, validates the command, and atomically persists it with its event in PostgreSQL.
2. The Worker Controller receives commands over an outbound authenticated connection to the cloud Control Plane (long polling or stream).
3. The Controller delivers the command to the Supervisor over a restricted channel with run-scoped credentials.
4. The Supervisor invokes the runtime adapter and returns status where available.
5. The Controller verifies actual state in Kubernetes, the Gateway, and available GitHub results.
6. On disconnect, the command is retained until its deadline; re-delivery must not repeat already-completed irreversible operations.

Use at-least-once delivery, sequence numbers, idempotency keys, optimistic concurrency, and a fencing token (`LeaseEpoch`). Do not claim exactly-once for external side effects. GitHub comments and checkpoint publications carry a stable operation ID for deduplication. When the lease expires, the local worker stops new work per local policy even if the cloud is unreachable.

### 16.5. Budgets and soft termination

Example policy (configurable, non-normative): warn at 85%, finalize at 95%, hard limit at 100%. Soft limit is best expressed as the remainder required for a pre-allocated finalization reserve.

Finalization instruction:

```text
Your execution budget is nearly exhausted. Do not begin new implementation work.
Stop unnecessary background processes. Save current progress on the assigned
branch. Commit and push safe changes if possible. Publish a concise GitHub issue
comment describing completed work, remaining work, test results and known issues.
Do not merge, deploy to production, disclose secrets or claim unverified success.
Return a final status report before the deadline.
```

Sequence:

```mermaid
sequenceDiagram
    participant G as LLM Gateway
    participant C as Control Plane
    participant W as Worker Controller
    participant A as Agent Supervisor
    participant K as Kubernetes
    participant J as Checkpoint Job
    G->>C: Soft limit reached
    C->>W: Finalize with deadline
    W->>A: Deliver finalization instruction
    A-->>W: Status / GitHub references
    alt Completed before deadline
        W->>G: Revoke remaining LLM access
    else Timeout or hard limit
        W->>G: Revoke and cancel streams
    end
    W->>K: Stop Agent Job and workspace writers
    W->>J: Save available workspace without LLM
    J-->>W: Artifact / commit reference or failure
    W-->>C: Terminal outcome and cleanup status
```

The hard limit does not await graceful finalization: the Gateway blocks new requests and the Controller initiates shutdown. Revoking a token and cancelling an HTTP stream do not stop inference that the provider has already begun.

`Pause` is confirmed only after a runtime-defined safe point and the cessation of new LLM turns. Background processes may require separate termination; if a reliable pause is impossible, the platform offers checkpoint + stop + resume-as-new-attempt. By default, a paused run continues to consume its wall-clock deadline.

### 16.6. Checkpoint and emergency save

**Graceful checkpoint (AI-assisted).** The agent may save changes to the assigned feature branch, create a WIP commit, push, publish a comment and report. Incomplete results are labeled WIP / incomplete. Merge into `main` is forbidden.

**Forced checkpoint (no LLM).** After all untrusted writers are stopped, the Controller starts a separate Job from a trusted image. The workspace PVC is not deleted until the checkpoint completes or the retention deadline expires.

The Checkpoint Job:

- mounts the original workspace read-only and uses a separate temporary working directory;
- saves permitted sources, changes, Git diffs, test reports, and available logs;
- excludes credentials, secret-bearing `.env` files, the home directory, runtime secrets, and arbitrary external symlinks;
- does not execute project code, hooks, filters, submodules, or commands from repository configuration;
- uses a safe trusted Git context for publication where needed rather than trusting the agent's `.git/config`;
- computes the artifact SHA-256 and stores a manifest and completeness status;
- when permitted, publishes a separate checkpoint branch or artifact reference using separate scoped credentials.

On suspicious data, only the permitted portion is saved, or a quarantined artifact is kept without publishing to GitHub. Secret scanning reduces but does not eliminate the risk of leaked secrets. If GitHub is unavailable, local save and later publication proceed independently with retry and deduplication.

**Recovery.** The next run receives the TaskId, a checkpoint reference, the current requirements revision, and new credentials. Restoring a Copilot session is permitted only where the specific runtime version demonstrably supports it; otherwise a new session is created with a report and the sources. A PVC/checkpoint is not a process-memory snapshot. Node loss, disk loss, or PVC deletion before a save can lose the latest changes; periodic external checkpoints reduce RPO.

### 16.7. Agent Supervisor and runtime adapter (.NET)

The Supervisor is a small process in the attempt Pod, not a coding engine. It ships as its own image and runs as its own container beside the agent image, so the untrusted agent process shares neither a PID namespace nor an environment with the process that holds the Control Plane credential ([ADR-0044](docs/adr/0044-supervisor-is-a-separate-image.md)). A coding engine sits behind `IAgentRuntime`: Pi's RPC mode is the first adapter that ships with the vertical slice, and Copilot CLI remains a supported engine whose SDK/CLI choice is still ADR-0006. Neither engine is the Supervisor, and the adapter boundary does not depend on either one's features.

Conceptual interface (not official SDK signatures):

```csharp
public interface IAgentRuntime
{
    RuntimeCapabilities Capabilities { get; }
    Task<RuntimeSession> StartAsync(AgentTask task, CancellationToken ct);
    Task<DeliveryResult> SteerAsync(string sessionId, AgentInstruction instruction, CancellationToken ct);
    Task<RuntimeAbort> AbortTurnAsync(string sessionId, CancellationToken ct);
    Task<RuntimeStatus> GetStatusAsync(string sessionId, CancellationToken ct);
    IAsyncEnumerable<RuntimeEvent> EventsAsync(string sessionId, CancellationToken ct);
}
```

Capabilities: `SupportsImmediateSteering`, `SupportsQueueing`, `SupportsAbortTurn`, `SupportsSessionResume`, `SupportsSafePause`, `SupportsStructuredEvents`.

Adapter selection is a registry: each configured name maps to one `IAgentRuntime` implementation, and an unknown name is a startup refusal. Adding an engine is a new implementation plus one registration, not a change to the Supervisor loop or another host composition branch.

The Pi adapter starts `pi --mode rpc --no-session -na --no-approve --provider <id> --model <id>` in the run's workspace. It does so over one of two transports, selected by `Supervisor:Runtime:Transport`: `Process` starts Pi as a child of the Supervisor with its stdio pipes, and `Bridge` connects to a loopback bridge inside the agent container, which starts Pi as its own child and relays the same JSONL records, so the two containers of an attempt Pod need no shared PID namespace and no cloud route ([ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)). A bridge that cannot be reached refuses the start with `AdapterUnavailable` rather than launching nothing and reporting running; it listens on `127.0.0.1` only, carries no credential, and ends Pi and its process group when the Supervisor closes the connection. The per-session `models.json` and steer key are written on a volume both containers mount (`SharedVolumePath` as the Supervisor sees it, `AgentDirectoryPath` as Pi does), so the frame names a path the agent container can open. The bridge is the same `@forge-fleet/agent` package as the steering extension, as two process roles. It uses `AgentTask.WorkspacePath` when a caller supplies one and otherwise `Supervisor:Runtime:WorkspacePath`; no run assignment or worker lease carries a workspace path yet, so the configured value is today's only production producer. When neither is present the start is refused rather than inheriting the Supervisor's own directory. A start without an attempt-scoped token is refused too. For each session the adapter creates a `0700` agent directory and writes a `models.json` whose provider `baseUrl` is the Gateway and whose `apiKey` is the attempt token; the child receives only an allowlisted non-credential environment, so no upstream provider key is written or inherited. The directory is removed when the session stops, exits, or the start fails. Agent records are relayed through a bounded event buffer; a finished session keeps only a copied tail of at most 256 events (trimmed toward 2 Mi characters of payload, newest event always kept) for the bounded finished-session history, not the whole buffer. A single record over the configurable `MaxRecordBytes` is dropped and the stream resynchronizes at its LF; a malformed record is logged, counted, and dropped too, because framing is stateless and a lost response already times out honestly. The durable event log has no production consumer of this relay yet, so drops are counted rather than allowing unbounded memory.

When the adapter's session ends the Supervisor sends the fenced finish report from [§12.3](#123-control-plane-api--agent-runs), mapping a zero process exit to `Completed` and a non-zero, signalled, or unobservable result to `Failed`; the report is the claim, while the Control Plane decides the transition and appends `RunFinished`. A run whose adapter never reports still ends by its deadline through the reconciler. SPEC §11.2, §11.4.

Pi is queue-only unless the pinned steering extension package is present, consumed the per-session key file before the initial prompt, and its loopback health check accepts the attempt's steer key. With that channel, `Immediate` is delivered through the extension and never written to Pi's stdin; without it, `Immediate` and `RestartFromCheckpoint` are explicit capability refusals, and the adapter never substitutes `Enqueue`. A missing package writes no key file and probes nothing; an unconsumed key file is deleted before the prompt and the session stays queue-only, so an agent tool cannot answer as the extension. A queued steer is `Applied` only when Pi reports its disposition `queued`, not when an extension reports it `handled`. The key is minted with the attempt token, kept out of the image, `models.json`, events, audit rows, and logs, checked by the adapter before a delivery request, and checked again by the extension. Abort sends Pi's `abort` command but never claims the provider stopped billing (LLM-04). Pi events are relayed as agent-sourced, structured events. Stopping closes stdin, waits the configured grace, then kills the process tree so no grandchild survives; a stdout pump that ends while the session is live is reaped like an exit rather than left as a running session that can no longer hear the agent. Session resume and safe pause are not advertised. [ADR-0043](docs/adr/0043-pi-immediate-steering-extension-channel.md).

Checkpoint and forced shutdown are platform capabilities and must not depend on an engine offering a same-named feature. An engine that cannot steer mid-turn may use separate turns or a new session, but a declared mode it cannot honour is a refusal, never a silent downgrade. Do not emulate an interactive terminal by parsing stdout when an official interface provides the required semantics.

To be verified on pinned versions: Pi and Copilot through the Gateway with a cloud and a self-hosted provider; immediate/enqueue delivery during tool execution; abort and the fate of subprocesses; session persistence across Pods; streaming usage. These are not guaranteed until a real-provider PoC, even though the Pi protocol adapter is tested against a scripted Pi and has an opt-in real run.

### 16.8. Kubernetes lifecycle

- The agent runs as a Job; the Workspace PVC has an independent lifecycle.
- `activeDeadlineSeconds` is an outer runtime fuse. It must account for the finalization reserve but does not replace the application deadline.
- `terminationGracePeriodSeconds` sets the upper bound for graceful Pod termination; it is not guaranteed checkpoint time under OOM or node loss.
- The Supervisor handles SIGTERM cleanly; the Worker Controller does not rely on `preStop` for mandatory data preservation.
- The Controller stops the Job and other writers, verifies termination, then starts the Checkpoint Job.
- TTL for finished Jobs and namespace deletion align with checkpoint/retention. A separate janitor removes residual resources and registry artifacts.
- Under network partition the Gateway keeps enforcing budgets independently; local deadlines prevent unbounded work while the Control Plane is unreachable.
- Under OOM, node loss, or forced Pod deletion, only available data is preserved. No last graceful turn is guaranteed.

### 16.9. Declarative policy

Proposed CRD. Percentages are integers, durations in seconds. The source of truth is the versioned Control Plane policy, replicated into K3s. Changes via Kubernetes are allowed only for an authorized operator under a defined reconciliation process.

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: AgentLifecyclePolicy
metadata:
  name: default-developer
spec:
  steering:
    enabled: true
    allowHuman: true
    allowProjectManager: true
  budget:
    maxInputTokens: 500000
    maxOutputTokens: 100000
    warningPercent: 85
    finalizationPercent: 95
    hardLimitPercent: 100
    reservedInputTokens: 25000
    reservedOutputTokens: 8000
  execution:
    maxDurationSeconds: 5400
    offlineLeaseTimeoutSeconds: 120
  checkpoint:
    enabled: true
    intervalSeconds: 600
    onPause: true
    onTermination: true
    retentionSeconds: 86400
  finalization:
    gracePeriodSeconds: 120
    pushAssignedBranch: true
    publishGitHubComment: true
  termination:
    revokeCredentials: true
    preserveWorkspace: true
    checkpointTimeoutSeconds: 180
  recovery:
    allowNewAttemptFromCheckpoint: true
    allowSessionResumeIfSupported: true
```

Values are illustrative. When percentage thresholds and fixed reserves both apply, the earlier finalization condition wins so the reserve is not exhausted. Each hard limit applies independently. To change policy on an active run, the server must validate new limits against consumed budget and outstanding reservations.

### 16.10. Telegram and UI

Run card contents: task and branch, actual state, heartbeat, last observed tool event, input/output budget, deadline, checkpoint, build/test results, GitHub links.

Available actions: Steer, Pause, Resume, Checkpoint, Status, Extend Budget, Finalize, Kill. Consequential commands require explicit confirmation per policy. Kill during a security incident may be initiated by automated policy without user confirmation.

A surface reads availability from `GET /v1/agent-runs/{id}/command-permissions`
([§12.3](#123-control-plane-api--agent-runs)) rather than deriving it from the run's state, which
answers with the submit path's verdict for every command and, as data, whether each one needs
confirmation.

The UI MUST distinguish `Accepted` from `Applied`, factual data from agent self-reporting, and must show offline state and stale metrics. Telegram identity is verified by trusted numeric ID; forwarded message text is not authority to command.

### 16.11. Events and observability

Core events: `RunStarted`, `CommandAccepted`, `CommandDelivered`, `CommandApplied`, `CommandFailed`, `BudgetWarning`, `BudgetFinalizationStarted`, `BudgetHardLimitReached`, `CredentialRevoked`, `CheckpointStarted`, `CheckpointSaved`, `CheckpointFailed`, `AgentTerminated`, `RunFinished`, `CleanupCompleted`.

Metrics: steering delivery latency; failed/expired command ratio; actual input/output tokens and unknown usage; budget overshoot; finalization time; checkpoint success ratio; RPO; cleanup duration; orphan resources.

Correlate by `RunId`, `AttemptId`, `CommandId`, and trace ID via OpenTelemetry. Never store access tokens, full env dumps, or secrets in comments or logs. Agent events are labeled self-reported; Kubernetes and Gateway state is independently observed.

### 16.12. Failure modes

| Scenario                         | Reaction                                                                          |
| -------------------------------- | --------------------------------------------------------------------------------- |
| Agent ignores Finalize           | Revoke access, deadline shutdown, forced checkpoint                               |
| Model provider unavailable       | Finalization without LLM via a separate Job                                       |
| GitHub unavailable               | Local artifact, bounded retries, publication status pending                       |
| Worker host powered off          | Run offline/lost after lease timeout; commands retained; recovery from checkpoint |
| Duplicate command delivery       | Idempotency + sequence + deduplication                                            |
| PM attempts a budget increase    | Authorization denied, audit event                                                 |
| Agent forges its status          | Cross-check independent sources; enforcement outside                              |
| Kill during Finalizing           | Immediate transition to Terminating; ordinary commands cease                      |
| Pod OOM / node loss              | Best-effort checkpoint of available data; outcome Failed/Lost                     |
| Disk exhausted / PVC unavailable | `CheckpointFailed`; no false `Saved`; notify operator                             |
| Lost GitHub push response        | Verify remote commit SHA / operation ID before retry                              |

## 17. Security and managed egress

The threat model is stated in [§8](#8-trust-boundaries); this section defines the controls that address it.

| Requirement                  | Mechanism                                                                                                                                |
| ---------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------- |
| **SEC-01. Isolation**        | VM without shared folders, host credentials, or LAN; firewall blocks host/node/metadata, IPv4 and IPv6.                                  |
| **SEC-02. Pod restrictions** | Non-root, seccomp, drop ALL, no privilege escalation, no hostPath/hostNetwork/hostPID, no service account token. Admission policy.       |
| **SEC-03. Egress**           | Default-deny ingress/egress; only exact proxy/API/service peers and filtered DNS allowed. Proxy mandatory for external HTTP(S).          |
| **SEC-04. Domain ACL**       | Squid or equivalent; validation of CONNECT, ports, DNS/IP, private ranges, and redirect policy; block direct IPs and UDP/QUIC.           |
| **SEC-05. GitHub**           | Separate App identities/permissions; short-TTL `GH_TOKEN`; App private key outside the workspace; `main` protected, no bypass.           |
| **SEC-06. Secrets**          | Separate tokens for LLM, workspace, registry; rotation, revocation, redaction; the application does not inherit the agent environment.   |
| **SEC-07. Builder**          | Separate per-build sandbox with no shared daemon or global secrets; scoped registry push; security-profile exceptions only after review. |
| **SEC-08. Supply chain**     | Pinned image digests, SBOM, dependency scanning, signed release artifacts, pipeline change review.                                       |

NetworkPolicy filters L3/L4, not hostnames [2]. `HTTP_PROXY` / `HTTPS_PROXY` are convenience settings, not a barrier. A DNS proxy constrains names and prevents arbitrary lookups; external DNS/DoH endpoints should be blocked where possible.

Allowed sites can themselves become an exfiltration channel. HTTPS CONNECT does not reveal URL paths; strict repo-level filtering requires a dedicated GitHub broker/API rather than domain ACLs alone.

## 18. Egress profiles and credentials

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: EgressProfile
metadata: { name: dotnet-developer }
spec:
  inherits: [github, docs-common, docs-dotnet, packages-nuget]
  allowedDomains: [docs.automapper.org, www.npgsql.org]
  deniedDomains: []
  allowedPorts: [443]
```

Private-network and IP-literal denials are **global and non-overridable**, so they are not profile fields: the reconciler applies them to every workload and profile data cannot widen them. The full model, including inheritance, wildcard semantics, and temporary grants, is [docs/egress-profiles.md](docs/egress-profiles.md).

The reconciler validates configuration and applies it atomically. Each workspace is assigned an identity that the proxy does not trust from an arbitrary HTTP header — for example, scoped proxy credentials plus source restrictions and separate profiles. Removing a domain requires closing live tunnels or terminating the workspace under strict revocation.

| Source           | Default access                                                                                  |
| ---------------- | ----------------------------------------------------------------------------------------------- |
| Agent Pod        | Proxy, LLM Gateway, Workspace API, its own test services.                                       |
| Builder          | Proxy for dependencies and base images; its own registry repository. Not the LLM/GitHub broker. |
| Test Browser     | Only its own application and permitted test endpoints.                                          |
| Research Browser | Separate opt-in external-site profile, without agent secrets.                                   |
| Application      | Its own DB/cache; no external internet until a capability is approved.                          |
| Node/containerd  | Registry and trusted image mirrors; external firewall and allowlist separate from Pod policies. |

### 18.1. GitHub token lifecycle

A GitHub App installation token expires after one hour [3]. Issue it only for specific repositories and permissions.

`GH_TOKEN` is available to the agent process and potentially to any code in the same environment; this is an accepted residual risk. Do not confuse the `gh` installation token with Copilot authentication: BYOK is configured separately, and env-variable conflicts must be verified [1].

For long attempts, use controlled re-authorization or a short attempt; never place the App key in the Pod. Where strict protection of branch/API operations is required, move to an application-level broker and repository rulesets.

---

# Part V — Quality

## 19. Reliability, data, and operations

| Failure                  | Expected behavior                                                                                                                     |
| ------------------------ | ------------------------------------------------------------------------------------------------------------------------------------- |
| Worker host powered off  | Worker offline, lease expires; tasks wait or are reassigned. On reconnect, reconcile stale resources by epoch.                        |
| Cloud unavailable        | No new leases; running Jobs are bounded by the local deadline and token TTL. Fail closed for new authorization.                       |
| Gateway / LLM timeout    | Bounded retries with backoff; do not repeat unknown spend without reconciliation. Distinguish provider errors from budget exhaustion. |
| Build / registry failure | Never deploy a failed build; retain bounded logs; retry with a new build ID.                                                          |
| Cancel                   | Revoke grants, cancel the stream, delete the Job and child workloads; reconcile orphan resources.                                     |
| DB restart               | Restore durable state, replay the event log; dedupe side effects.                                                                     |
| Disk full                | Block new builds, quota alert, retention cleanup without deleting in-use images.                                                      |

### 19.1. Non-functional targets (MVP goals)

Two parallel Devs plus one PM/QA within resource limits. p95 control API < 500 ms excluding long operations. Heartbeat 15 s / lease 60 s. Local deadline 90 min. Cancellation request within 30 s of an online worker when Kubernetes is reachable.

All values are verified on the real configuration. Daily PostgreSQL backup, restore test before beta. RPO 24 h / RTO 2 h are starting targets, not an SLA.

### 19.2. Observability and operations

OpenTelemetry with `trace.id`/`task.id`/`attempt.id` attributes (and the rest of the allowlist in `Contracts.Observability.ObservabilityAttributes`). Prometheus metrics: queue age, lease expirations, tokens, denied egress, build duration, cleanup lag. Structured logs with redaction.

Helm installation, versioned config, EF Core migrations, health/readiness, backup runbook. No public API without auth/TLS.

## 20. Acceptance criteria

### 20.1. Platform (AC)

| ID / scenario            | Success criterion                                                                                                                                          |
| ------------------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **AC-01. E2E**           | From an Issue the agent modifies a .NET sample, builds/tests, creates an image, starts DB+app, gets HTTP 200 and a PR; QA verifies the SHA.                |
| **AC-02. Network**       | `curl`, Python sockets, Chromium, and the builder cannot reach a forbidden domain/IP/LAN/metadata; the permitted endpoint works. Verify DNS/IPv6/redirect. |
| **AC-03. Policy change** | Owner changes the allowlist; the new policy is applied and audited; under strict revoke the old tunnel is closed.                                          |
| **AC-04. Budget**        | Concurrent requests do not over-reserve; after the hard limit new requests are rejected and the Job stops. Unknown usage is labeled.                       |
| **AC-05. Isolation**     | Attempts to read another workspace, Secret, API, or node socket, or to use privileged/hostPath, are rejected.                                              |
| **AC-06. Build**         | Uncommitted code builds; context hash and digest are stored; unauthorized push or a different digest is rejected.                                          |
| **AC-07. Recovery**      | Worker-host disconnect or DB restart loses no task; an old lease cannot complete a new attempt; the PR is not duplicated.                                  |
| **AC-08. Cleanup**       | Cancel/TTL removes namespace, credentials, and PVC per policy; registry GC does not damage active images.                                                  |
| **AC-09. QA**            | An independent Job detects a deliberately introduced defect; the result is bound to the exact commit.                                                      |
| **AC-10. Install**       | A clean K3s install passes the documented quickstart on both AMD64 and ARM64; each architecture is exercised in CI; unsupported paths are labeled.         |

Testing: xUnit; integration with PostgreSQL/Testcontainers in trusted CI; fake LLM and fake GitHub; K3s E2E; security regression suite; fault injection. Before public beta, an external threat-model review or independent review.

### 20.2. Lifecycle (LC)

| ID        | Check                                                     | Expected result                                                                                                                      |
| --------- | --------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------ |
| **LC-01** | Human sends Steer to an active run                        | Command persists, is delivered, and its real status is shown                                                                         |
| **LC-02** | Runtime does not support Immediate                        | Explicit capability error; no hidden mode substitution                                                                               |
| **LC-03** | Soft limit reached                                        | New ordinary work blocked by Gateway; only the finalization reserve is available                                                     |
| **LC-04** | Hard limit reached                                        | New requests blocked independently of the Supervisor; Job stops within the defined operational timeout when the cluster is reachable |
| **LC-05** | LLM unavailable at shutdown                               | Forced checkpoint saves the available workspace without an LLM                                                                       |
| **LC-06** | GitHub unavailable                                        | Artifact saved; publication is not marked successful                                                                                 |
| **LC-07** | Repeated command with the same key                        | No duplicated logical side effect                                                                                                    |
| **LC-08** | PM manages another run or raises budget without authority | 403 and audit                                                                                                                        |
| **LC-09** | Worker loses connection to Control Plane                  | Local lease/deadline policy stops new work; events reconcile after reconnect                                                         |
| **LC-10** | Agent tries to bypass the Gateway or change a limit       | Network access and authorization forbid it                                                                                           |
| **LC-11** | Kill during streaming/tool execution                      | Access revoked, Pod stopped; external spend reflects uncertainty                                                                     |
| **LC-12** | Workspace contains malicious Git hooks and symlinks       | Checkpoint Job does not execute them and does not read outside the permitted tree                                                    |
| **LC-13** | Namespace cleanup fails                                   | Run outcome retained; janitor retries cleanup; operator sees the error                                                               |
| **LC-14** | Resume after a crash                                      | New attempt receives a new credential scope and current requirements; prior-session support is not assumed                           |

Run LC tests with a mock runtime, mock LLM Gateway, real K3s, and fault injection. A separate integration PoC with Copilot plus a real LLM provider is mandatory before claiming live-steering support.

---

# Part VI — Delivery

## 21. Roadmap

| Stage / estimate   | Outcome / gate                                                                                                                                     |
| ------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------- |
| **M0 • 1–2 weeks** | PoC: Copilot BYOK through the gateway, `gh` App token, cross-architecture images, BuildKit sandbox. Gate: all four work without broad credentials. |
| **M1 • 2–3 weeks** | Worker, namespace lifecycle, agent image with the Pi RPC runtime adapter, basic policy, lease/cancel, logs. Gate: one Job completes reproducibly.  |
| **M2 • 3–4 weeks** | Workspace CLI, context store, BuildKit, registry, Postgres/Redis, deployment. Gate: AC-06 and the full build/run loop.                             |
| **M3 • 2–3 weeks** | Egress profiles, LLM reservations, hard limits, security regressions, browser. Gate: AC-02–05.                                                     |
| **M4 • 3–4 weeks** | PM/Dev/QA, GitHub Issues/PRs, Telegram, durable workflow, recovery. Gate: AC-01/07/09.                                                             |
| **M5 • 2–3 weeks** | Helm quickstart, examples, AMD64/ARM64 CI, docs, threat model, release v0.1. Gate: an external user installs independently.                        |
| **Post-MVP**       | UI, additional images and providers, Agent Sandbox adapter, stronger isolation.                                                                    |

Total 13–19 weeks of engineering is a planning hypothesis for one developer; calendar time depends on available hours, integration complexity, and security review. This is not a promise.

Vertical slice first, then breadth. Minimum security from day one — not after the MVP.

### 21.1. Lifecycle implementation order

1. **Lifecycle foundation** — AgentRun state machine, durable commands, audit, cancellation, hard timeout, scoped credentials.
2. **Budget enforcement** — Gateway accounting, reservations, soft/hard limits, finalization reserve.
3. **Checkpoint** — persistent workspace, independent Checkpoint Job, artifact manifest, retention, and recovery.
4. **Runtime adapter** — Supervisor, Pi RPC adapter shipping with the vertical slice, Copilot SDK/CLI PoC, capabilities, steering, abort, status events.
5. **Human interface** — Telegram/API, confirmations, reports, PM delegation.
6. **Advanced recovery** — pause/resume, runtime session persistence, periodic checkpoints, chaos tests, policy CRD.

For the MVP the following are mandatory: hard stop, safe finalization, forced checkpoint, and authorized task adjustment at least at turn boundaries. Mid-turn steering and full pause/resume ship only after the runtime semantics are confirmed.

## 22. Repository layout and engineering approach

```
src/ForgeFleet.ControlPlane   src/ForgeFleet.Worker  src/ForgeFleet.Workspace.Cli
src/ForgeFleet.LlmGateway     src/ForgeFleet.Contracts  src/ForgeFleet.Integrations
src/ForgeFleet.Workspace.Api  src/Shared
images/{gateway,buildkit-sandbox,base,dotnet,java,python,go,node}
charts/  examples/  docs/{adr,architecture,guides,security}/
tests/unit/  (integration, e2e, and security suites are planned)
```

Project folder names equal their assembly names, so `src/ForgeFleet.Worker` builds
`ForgeFleet.Worker` ([ADR-0001](docs/adr/0001-dotnet-modular-monolith.md)). Not every path above
exists yet — [AGENTS.md](AGENTS.md) and [§27](#27-contract-status) record what is implemented.

A modular monolith with clear trust boundaries, plus separate processes for functions that hold sensitive credentials where necessary.

Write ADRs for .NET, sandbox runtime, auth, storage, and policy ownership, following the criteria in [the ADR policy](docs/adr/README.md#when-to-write-one) — an ADR records a decision SPEC leaves open, never a contradiction of it. Do not rewrite ready-made infrastructure components.

---

# Part VII — Appendix

## 23. Prior art and reuse

Solutions for autonomous teams, sandboxes, and developer environments already exist. Positioning must rest on measurable differences, not on the claim of being "the first AI orchestrator". Where an existing component already covers a need, integrate with it or contribute upstream rather than reimplement it.

| Adjacent project                 | What to consider                                                                                                                                      |
| -------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------- |
| OpenHands / Agent Canvas [6]     | Substantial overlap: self-hosted teams, third-party agents, sandbox. Check integration potential and differentiation on egress, budget, build/deploy. |
| Kubernetes SIG Agent Sandbox [7] | CRD/controller for stateful agent workloads. Do not rewrite sandbox lifecycle if upstream covers the needed scenarios; consider a backend adapter.    |
| BuildKit / Distribution [4,8]    | Ready-made build and storage infrastructure. The platform's value is safe composition and a restricted API.                                           |
| Copilot CLI [1]                  | Not a core competitor: a replaceable runtime. Do not tie the platform to a single LLM, subscription, or model auth.                                   |

## 24. Open source and licensing

The platform core is licensed under Apache-2.0. The licensed surface covers the Control Plane, Worker, Workspace CLI/API, LLM Gateway, broker interfaces, policy engine, build orchestration, service catalog, Helm charts, tests, threat model, docs, and Dockerfiles.

Apache-2.0 is permissive and includes an explicit patent grant [9]. Unlike a closed security engine, open code lets anyone independently verify the claimed boundaries.

Considered alternatives:

| Model                  | Pros / trade-offs                                                                                      |
| ---------------------- | ------------------------------------------------------------------------------------------------------ |
| Fully OSS (Apache-2.0) | Easiest adoption and trust; broad contributions. Permits any downstream use, including redistribution. |
| OSS (AGPL-3.0)         | Obligation to offer the corresponding source of a modified network version; may deter some adopters.   |
| Open core              | OSS core plus separate proprietary modules; risk of fragmentation and distrust.                        |
| Source available       | Usage restrictions are possible, but it is not OSI open source if fields of use are restricted.        |

Keep private: real credentials and deployment configuration, customer data, private repositories and prompts, and personal telemetry.

The Apache-2.0 grant does not extend to third-party Copilot CLI, models, or cloud services. Verify distribution terms for binaries and images, BYOK/automation terms, trademarks, and model licenses. Without redistribution rights, publish a Dockerfile/installer the user runs themselves rather than a ready image containing that binary.

**Governance.** `LICENSE`, `NOTICE` (where required), `THIRD_PARTY_NOTICES`, SPDX SBOM, `CONTRIBUTING`, `SECURITY.md` with private disclosure, `CODE_OF_CONDUCT`, DCO sign-off.

Verify employer IP and contract obligations, plus rights to AI-generated contributions, before publishing. Use a CLA only if genuinely required; do not add one retroactively. Already-granted licenses are not revoked merely by changing the future license. Legal review is mandatory before publication.

## 25. Open decisions and ADR backlog

Requiring confirmation: working name; limits; real cloud VM size; CNI/proxy choice; BuildKit rootless security context on both architectures; Copilot CLI BYOK streaming/auth/redistribution; registry token service; artifact backend; GitHub rulesets on the available plan.

The Apache-2.0 grant is in effect for the published source. No PoC, pentest, benchmark, or trademark check has been performed.

Lifecycle ADR backlog:

- Copilot SDK vs CLI-only adapter and the specific API version.
- Command transport Controller ↔ Supervisor (polling, stream, mTLS).
- Format and location of checkpoint artifacts, encryption, and retention.
- GitHub credential model for checkpoint publication.
- Research access: a bounded gateway rather than open hostnames ([§18](#18-egress-profiles-and-credentials)); the design is [ADR-0014](docs/adr/0014-bounded-research-gateway.md), Proposed.
- Exact streaming usage accounting per provider and the reservation mechanism.
- Pause semantics for background processes and shell tools.
- Behavior under network partition and prolonged worker-host disconnection.
- Where the LLM Gateway process runs. [§6.1](#61-what-runs-where)/[§6.3](#63-components) put it on the cloud host;
  the Worker's attempt-namespace peer set and
  [ADR-0040](docs/adr/0040-the-llm-gateway-is-a-direct-attempt-peer.md) assume a Gateway reachable as a cluster
  namespace, whose network policy
  [charts/forgefleet-gateway](charts/forgefleet-gateway/README.md) owns in both directions. Moving the process
  into the cluster would put its PostgreSQL budget state behind a cluster-to-cloud database path that
  [§6.1](#61-what-runs-where) does not allow, so the placement is decided before an install ships the Gateway.
- Acceptable shutdown time limits, RPO, and periodic-checkpoint load.

All of these require practical verification. This document does not assert that they are implemented or that a specific runtime guarantees the corresponding capabilities.

## 26. Sources

1. GitHub Copilot CLI: BYOK and authorization — https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-llm-models
2. Kubernetes: Network Policies — https://kubernetes.io/docs/concepts/services-networking/network-policies/
3. GitHub Apps: installation access token — https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-an-installation-access-token-for-a-github-app
4. BuildKit: rootless and build engine — https://github.com/moby/buildkit/blob/master/docs/rootless.md
5. K3s: private registry configuration — https://docs.k3s.io/installation/private-registry
6. OpenHands: repository and Agent Canvas — https://github.com/OpenHands/OpenHands
7. Kubernetes SIG Apps: Agent Sandbox — https://github.com/kubernetes-sigs/agent-sandbox
8. CNCF Distribution: documentation — https://distribution.github.io/distribution/
9. Apache License 2.0: license text — https://www.apache.org/licenses/LICENSE-2.0

Additional lifecycle references:

- GitHub Copilot SDK — https://github.com/github/copilot-sdk
- GitHub Copilot CLI — https://docs.github.com/en/copilot/concepts/agents/about-copilot-cli
- Kubernetes Jobs — https://kubernetes.io/docs/concepts/workloads/controllers/job/
- Kubernetes Pod lifecycle — https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/
- Kubernetes Persistent Volumes — https://kubernetes.io/docs/concepts/storage/persistent-volumes/
- Ollama API — https://docs.ollama.com/api

Sources were used as a technical basis as of 2026-11-30. References [8–9] are official reference addresses; specific terms and versions must be re-verified during implementation. This document is not a security audit.

## 27. Contract status

Every contract Forge Fleet defines is designed here and implemented nowhere else. This table is the single place that tracks which parts exist. When a contract is implemented, change one row — do not add a status note in the body text.

Status values: `Designed` (specified, not built) · `PoC` (prototype exists, semantics unconfirmed) · `Implemented` (shipped, versioned, tested) · `Real` (upstream API, used as-is).

| Contract                                                                                                                                                                                                                                                                       | Defined in                                                                                                                                                                                                                                                              | Status                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `AgentDefinition` / `EgressProfile` / `ServiceTemplate` CRDs                                                                                                                                                                                                                   | [§12.1](#121-agent-definition-proposed-crd--json)                                                                                                                                                                                                                       | Designed                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Workspace API v1 (`/workspaces/{id}/…`, `/operations/{id}`)                                                                                                                                                                                                                    | [§12.2](#122-workspace-api-v1)                                                                                                                                                                                                                                          | Designed                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Control Plane run API (`/v1/agent-runs/…`)                                                                                                                                                                                                                                     | [§12.3](#123-control-plane-api--agent-runs)                                                                                                                                                                                                                             | PoC — run creation/inspection (`POST`/`GET`), a project-scoped, cursor-paged run list (`GET /v1/agent-runs`) since [ADR-0032](docs/adr/0032-run-list-cursor-paging.md), command submission/inspection (`GET …/commands/{commandId}`), the run's command list with derived delivery status (`GET …/commands`, cursor-paged) ([ADR-0036](docs/adr/0036-command-list-delivery-status.md)), the worker lease API (a claim also returns the attempt's steer key, used only by the Pi extension channel), command delivery (pull, acknowledgement), and event history (`GET …/events`); `capabilities` omitted until an adapter exists, and `GET …/command-permissions` reports each command's submit-path verdict and confirmation policy while `deliveryModes` is `unknown` for the same reason ([ADR-0035](docs/adr/0035-command-permission-read.md)); runs are bound to a project and operator reads are project-scoped (`404` across projects) since [ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md), `POST /v1/projects` creates one, and `RunId`/`ProjectId` are integer keys while `AttemptId`/`AgentId` stay external text ids and `TaskId` is a minted key since intake (§10); a Worker can claim a run but nothing executes it; a background reconciler enforces the deadline and finishes a run ([ADR-0027](docs/adr/0027-run-deadline-reconciler.md)); capabilities are named authorization policies (`budget`, `kill`, `steer`, `checkpoint`, `finalize`, the task-intake `tasks`, plus the platform-wide `workers` and `metrics`) and a command whose type lacks a policy is refused `403` rather than allowed ([ADR-0031](docs/adr/0031-capabilities-as-authorization-policies.md)); the Worker reports the namespace it created and each cleanup step (`PUT …/runs/{runId}/workspace`, `PUT …/runs/{runId}/cleanup`, `GET …/cleanup`) so `WorkspaceId` and `CleanupStatus` are the platform's record ([ADR-0028](docs/adr/0028-worker-workspace-reconciler.md)) ; every capability refusal and every allow that persists a change is recorded in `control_plane.audit_events` and read by `GET /v1/audit-events`, a refusal committed on its own and an allow in the mutation's transaction ([ADR-0034](docs/adr/0034-durable-audit-trail.md))                                    |
| `workspace` CLI verbs                                                                                                                                                                                                                                                          | [§13.1](#131-cli-contract)                                                                                                                                                                                                                                              | Designed                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `AgentRun` / `AgentCommand` / `RunBudget` / `CommandDelivery` entities                                                                                                                                                                                                         | [§10](#10-data-model)                                                                                                                                                                                                                                                   | PoC — `AgentRun`, `AgentCommand`, `RunBudget`, `CommandDelivery` in Contracts; `CommandDelivery` is persisted one row per command per lease epoch and advanced only through `CommandDelivery.TryAdvance` (ADR-0022)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `Checkpoint` / `AgentEvent` entities                                                                                                                                                                                                                                           | [§10](#10-data-model)                                                                                                                                                                                                                                                   | `AgentEvent` PoC — type in Contracts; log in `control_plane.agent_events`, ordered per run by a unique `Sequence` and written with its change, read by `GET /v1/agent-runs/{id}/events` (history only); `Source` is `Observed`/`SelfReported`; retention deletes a finished run's events after the configured window, exempts `CredentialRevoked` by default, and reports `historyExpired` with survivors keeping their original sequences ([ADR-0042](docs/adr/0042-event-retention-by-run-age.md)); the `Starting → Pending` requeue emits no event (no vocabulary name). `Checkpoint` remains designed. ADR-0023                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `AuditEvent` entity and `GET /v1/audit-events`                                                                                                                                                                                                                                 | [§10](#10-data-model), [§12.3](#123-control-plane-api--agent-runs)                                                                                                                                                                                                      | PoC — type in Contracts (`AuditEvent`, `AuditTarget`, `AuditDecision`, `AuditDecisionReason`); table `control_plane.audit_events`, cursor-paged per project; a refusal commits on its own, an allow in the same transaction as the change it authorized; no retention yet. [ADR-0034](docs/adr/0034-durable-audit-trail.md)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `Task` / `TaskRevision` entities and task intake API                                                                                                                                                                                                                           | [§10](#10-data-model), [§12.3](#123-control-plane-api--agent-runs)                                                                                                                                                                                                      | PoC — `POST /v1/projects/{projectId}/tasks` creates a task in `Proposed` at revision 1, `POST /v1/tasks/{taskId}/revisions` appends an immutable next revision, and `GET /v1/tasks/{taskId}` / `GET /v1/projects/{projectId}/tasks` read it, project-scoped (`404` across projects); creation and revision writes need the `tasks` capability and their allow is audited; the instruction is stored as untrusted text and nothing schedules or executes it; `agent_runs.TaskId` is the minted `bigint` bound to `(TaskId, RequirementsRevision)`, and each run snapshots the revision's instruction, repository URL, and branch                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| Console sign-in and project task list                                                                                                                                                                                                                                          | [§12.3](#123-control-plane-api--agent-runs), [§16.10](#1610-telegram-and-ui)                                                                                                                                                                                            | PoC — `POST /v1/auth/login` mints a project-scoped JWT from a configured credential with the Development signing key; a wrong credential is `401`, an unknown field `400`, and a disabled login `503`; the React SPA holds the token in memory, returns to sign-in on `401`, and renders the cursor-paged `GET /v1/projects/{id}/tasks` answer without client-side project filtering; the Control Plane image builds the SPA into `wwwroot` so API and console share one origin, and `charts/forgefleet-control-plane` reflects that deployment. Production issuer deferred ([ADR-0003](docs/adr/0003-development-jwt-authentication.md)).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `Worker` entity and registration API                                                                                                                                                                                                                                           | [§10](#10-data-model)                                                                                                                                                                                                                                                   | PoC — `Worker` type in Contracts with the pure `IsReadyAt`/`ReadinessAt` predicate; `control_plane.workers` keyed by `WorkerId`; `PUT`/`POST`/`DELETE /v1/workers/{workerId}` register, heartbeat, and deregister; a lease claim is refused `409` for a worker that is unknown, draining, unready, or past its heartbeat timeout. `Unready` is the platform's verdict and nothing writes it yet; it survives a worker's own registration, heartbeat, and deregister/register cycle (deregistration tombstones rather than deletes). No event row (per-run log, no name). No capability scheduling. `GET /v1/workers` lists registered workers with readiness computed at the read instant and filters on the verdict, gated by the `workers` capability as a platform-wide read rather than a project scope; the schema carries no readiness column and a tombstoned worker is absent (ADR-0033). ADR-0025                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| Run state machine and command semantics                                                                                                                                                                                                                                        | [§11.2](#112-agentrun), [§16.2](#162-commands)–[§16.4](#164-delivery-and-reconciliation)                                                                                                                                                                                | Implemented in Contracts — a run can be created, leased, commanded, and ended by the deadline reconciler. A Supervisor moves `Starting → Running` through a fenced start report ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md)) and, when its adapter exits, reports the fenced finish that moves `Running → Finalizing → Finished` with `RunFinished` in the same transaction and revokes the attempt's LLM credential before commit; a repeat is idempotent. `Terminating → Checkpointing` is unreachable without the Checkpoint Job ([ADR-0027](docs/adr/0027-run-deadline-reconciler.md)). A provisioned run's cleanup is the Worker's, recorded through the workspace API; a run that was never provisioned has its cleanup recorded by the Control Plane ([ADR-0028](docs/adr/0028-worker-workspace-reconciler.md))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| Lease claim, heartbeat, release, and fencing epoch                                                                                                                                                                                                                             | [§11.3](#113-leases-and-fencing)                                                                                                                                                                                                                                        | PoC — Control Plane `POST /v1/workers/{workerId}/leases`, heartbeat, and release against PostgreSQL; the Worker polls, heartbeats, and releases, and provisions the attempt namespace and attempt Job from a fixed template; worker identity is the Development JWT subject (ADR-0003, ADR-0021); a claim is gated on worker registration readiness (ADR-0025); a namespace apply is fenced between render and record ([ADR-0028](docs/adr/0028-worker-workspace-reconciler.md))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| Per-attempt workspace: namespace, workspace PVC, quota, LimitRange, token-less ServiceAccount, and default-deny network policies, created and deleted by the Worker from a fixed template; cleanup recorded through the Control Plane                                          | [§16.8](#168-kubernetes-lifecycle), [§17 SEC-02](#17-security-and-managed-egress), [SEC-03](#17-security-and-managed-egress), [LC-13](#202-lifecycle-lc)                                                                                                                | PoC — `WorkspaceReconciler` in the Worker applies a deterministic, idempotent template (`WorkspaceTemplate` → `KubernetesWorkspaceCluster`, `KubernetesClient`) and deletes it on a finished run, reporting `InProgress`/`Succeeded`/`Failed`; RBAC denial fails closed at startup (`SelfSubjectAccessReview`) and on apply; unit tests render the objects and assert the negative controls. `charts/forgefleet-worker` charts the ServiceAccount, `ClusterRole`, and Deployment, and `scripts/worker/verify-worker-rbac.sh` compares the rendered rules with the Worker's own permission list with a negative control. The Worker also creates the attempt Job (`WorkspaceObjectRenderer.AgentJob`, optional `Worker:Workspace:Agent`) from the same fixed template, pinned to a digest and injected with no credential; it starts and was observed running in a real Docker Desktop Kubernetes cluster (#76), where it exits on the image's own missing-provider-key check. A real K3s run and a Supervisor inside the Job remain unverified, and namespace deletion does not satisfy [AC-08](#201-platform-ac) ([ADR-0028](docs/adr/0028-worker-workspace-reconciler.md))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Command delivery: pull with sequence cursor, at-least-once redelivery, expiry, epoch fence, acknowledgement, and the `CommandDelivered`/`CommandApplied`/`CommandFailed` events in the transition commit                                                                       | [§16.4](#164-delivery-and-reconciliation), [§11.3](#113-leases-and-fencing)                                                                                                                                                                                             | PoC — Control Plane `GET /v1/workers/{workerId}/runs/{runId}/commands` and acknowledgement against PostgreSQL; the Worker hands a command to a dispatcher that reports the adapter's answer (Applied/Failed) or Acknowledged when none is configured; the cloud ↔ worker transport is settled (ADR-0022), the Controller ↔ Supervisor half and mutual TLS remain open ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| Event names (`RunStarted`, `BudgetHardLimitReached`, …)                                                                                                                                                                                                                        | [§16.11](#1611-events-and-observability)                                                                                                                                                                                                                                | PoC — `AgentEventNames` is the contract and the transitions that exist emit them (`RunStarted`, `RunLeased`, `CommandAccepted`, `CommandDelivered`, `CommandApplied`, `CommandFailed`); `AgentTerminated`, `RunFinished`, and `CleanupCompleted` are now written by the deadline reconciler ([ADR-0027](docs/adr/0027-run-deadline-reconciler.md)); `BudgetWarning`, `BudgetFinalizationStarted`, `BudgetHardLimitReached`, `CheckpointStarted`, `CheckpointSaved`, and `CheckpointFailed` still have no producer. ADR-0023                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| `IAgentRuntime` adapter interface                                                                                                                                                                                                                                              | [§16.7](#167-agent-supervisor-and-runtime-adapter-net)                                                                                                                                                                                                                  | PoC — `src/ForgeFleet.Supervisor` is a small host with a config-selected adapter: the deterministic `FakeAgentRuntime` proves capability refusal, command application, and `Starting → Running`, and `PiRpcAgentRuntime` speaks Pi's JSONL RPC protocol over a child process. The Pi adapter starts in the configured workspace, refuses a missing workspace or attempt token, writes the attempt token only into a `0700` per-session `models.json`, gives the child an allowlisted non-credential environment, advertises queueing but not session resume, reports `Applied` only for Pi's `queued` disposition, sends `abort` without claiming billing stopped, relays agent events through a bounded buffer that stays reachable after an exit, reaps an exited process or a dead stdout pump, and kills the process tree on stop. Immediate steering is advertised only when the pinned extension package is present, consumed the one-shot key file, its loopback health check accepts the attempt's steer key, and this session is live; `Immediate` then travels over the extension and never over stdin. When the channel is absent or unreachable the session is queue-only and `Immediate` is an explicit refusal, never a queued fallback. `AgentTask.WorkspacePath` is accepted but unproduced: no run assignment or worker lease carries a workspace path, so operator configuration is today's only producer. A `Supervisor` claims a run, starts the adapter, reports it started (the only caller of `Starting → Running`), pulls commands, reports the adapter's answer, and reports the adapter's process result when its session ends (the only caller of `Running → Finalizing → Finished` with `RunFinished`). `RuntimeCapabilities.Supports` is the one capability predicate; an unsupported mode is an explicit refusal and never a downgrade. No Copilot adapter, no Job, no mutual TLS. The start report appends no event (no vocabulary name). The Pi adapter reaches Pi over either transport: a child process, or the loopback bridge in the agent container, whose `PiRpcAgentRuntimeBridgeTests` re-run every assertion above rather than restating them. ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md), [ADR-0041](docs/adr/0041-pi-rpc-runtime-adapter.md), [ADR-0043](docs/adr/0043-pi-immediate-steering-extension-channel.md), [ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)) |
| `AgentLifecyclePolicy` CRD (`forgefleet.io/v1alpha1`)                                                                                                                                                                                                                          | [§16.9](#169-declarative-policy)                                                                                                                                                                                                                                        | Designed                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Attempt-scoped gateway token: allowlist, TTL, request/concurrency caps, crash-safe in-flight leases, claim-scoped reservation held past a lapsed lease, finalization reserve and request allowance via a scoped credential, cancel/failure charged, reconcile, key confinement | [§15](#15-llm-gateway-and-budget-accounting), [§15.2](#152-gateway-musts-lifecycle-accounting)                                                                                                                                                                          | PoC — the Gateway mints, scopes, and accounts; the Control Plane now owns when it is minted and revoked ([ADR-0026](docs/adr/0026-control-plane-attempt-credential-lifecycle.md))                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| Control Plane attempt-credential lifecycle: mint-at-claim, reclaim-revoke-then-remint, transition revoke scopes, one-shot finalization credential, metadata-only persistence                                                                                                   | [§9.1](#91-command-authorization-and-precedence), [§11.3](#113-leases-and-fencing), [§15.2](#152-gateway-musts-lifecycle-accounting), [§16.4](#164-delivery-and-reconciliation), [§16.5](#165-budgets-and-soft-termination), [§19](#19-reliability-data-and-operations) | PoC — Control Plane mints the ordinary scope on claim and the finalization scope on the first `Finalize` pull, returns the raw token only in that response, and persists metadata (`CredentialExpiresAt`, limits) on `control_plane.agent_runs`; a re-claim revokes all before re-minting; `Finalizing` revokes ordinary, `Terminating`/`Checkpointing`/`Finished` revoke all, a failed revoke is `503`; a `Finalize` overtaken by `Kill` is `Superseded`. The Worker parses `AttemptToken`/`FinalizationToken`; the Supervisor forwards the attempt token into its runtime adapter. `FakeAgentRuntime` makes no LLM call; `PiRpcAgentRuntime` presents the token only to the Gateway through the per-session `models.json` and never receives the upstream provider key ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md), [ADR-0041](docs/adr/0041-pi-rpc-runtime-adapter.md)). ADR-0026                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| Gateway operator budget-extension endpoint (`PUT /v1/attempt-grants/{attemptId}/budget`) and the credential fields on the lease and delivery responses                                                                                                                         | [§16.2](#162-commands), [§16.5](#165-budgets-and-soft-termination), [§15.2](#152-gateway-musts-lifecycle-accounting)                                                                                                                                                    | PoC — the Gateway raises input/output/request/concurrency limits atomically, clamps the three token/request limits to Gateway policy exactly as a mint does, returns the enforced limits so the Control Plane records those rather than the request, refuses a concurrency outside policy, and refuses a ceiling below committed usage (`409` → `422` `BelowConsumedUsage`); `ExtendBudget` is gated on the `budget` capability by a named authorization policy (`403` before the handler), validated by a pure Contracts decision before the Gateway call, and serialized on the run row; `AttemptToken`/`CredentialExpiresAt` in the lease body and `FinalizationToken`/`CredentialExpiresAt` in the command delivery body. ADR-0026                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| Gateway wire API (`POST /v1/chat/completions`, non-streaming and `stream: true` event stream through one admission sequence) — provider streaming fidelity for tool calls stays `PoC required` below                                                                           | [§15](#15-llm-gateway-and-budget-accounting)                                                                                                                                                                                                                            | PoC                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| Gateway usage records (`/v1/usage/{attemptId}`), attributed per attempt and shared across instances                                                                                                                                                                            | [LLM-05](#151-functional-requirements)                                                                                                                                                                                                                                  | PoC — persisted in PostgreSQL; no retention or export                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| GitHub App installation token: RS256 App JWT, allowlisted permissions, key-location guard, mint-at-claim by the Control Plane, sealed at rest with a key outside the database, revoked on release and every terminal transition                                                | [§18.1](#181-github-token-lifecycle)                                                                                                                                                                                                                                    | PoC — the Control Plane mints a token scoped to the run's bound repository with `contents:write`, `pull_requests:write`, `checks:read`, `metadata:read` and returns it only in the `201` claim body; the token is persisted **sealed** (AES-256-GCM under `Integrations:GitHub:TokenSealingKey`) so any instance can revoke it, and enters no column, event row, audit row, or log in plaintext; a failed mint refuses the claim `503` `CredentialMintFailed` and leaves the run claimable; a release and a `Terminating`/`Checkpointing`/`Finished` transition revoke it, a failed revoke retried by the reconciler; the CLI and the Control Plane call one `IGitHubTokenBroker`; `Enabled` with missing coordinates fails startup. The Worker parses the token and carries it no further — no runtime consumes it yet ([#77](https://github.com/forge-fleet/forge-fleet/issues/77), [#79](https://github.com/forge-fleet/forge-fleet/issues/79)) — and no real GitHub was exercised. [ADR-0039](docs/adr/0039-installation-token-sealed-at-rest.md)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| BuildKit sandbox profile: rootless daemon, no insecure entitlements, controller-forced network mode                                                                                                                                                                            | [§13.2](#132-build-sequence), [§17](#17-security-and-managed-egress)                                                                                                                                                                                                    | PoC                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| Provider streaming fidelity (tool-call deltas through the stream) and real-provider usage accounting; revoking an attempt while a stream is in flight (a revoke stops new calls and leaves the live stream running); abort and subprocess behavior                             | [§15](#15-llm-gateway-and-budget-accounting), [§16.7](#167-agent-supervisor-and-runtime-adapter-net)                                                                                                                                                                    | PoC required                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Mid-turn steering through the pinned Pi extension channel                                                                                                                                                                                                                      | [§16.3](#163-steering-modes), [§16.7](#167-agent-supervisor-and-runtime-adapter-net)                                                                                                                                                                                    | PoC required — the adapter, attempt-scoped key, loopback extension, queue-only fallback, and image checks are implemented ([ADR-0043](docs/adr/0043-pi-immediate-steering-extension-channel.md)); no real-provider or Kubernetes deployment measurement exists yet, so the contract stays `PoC required` until an opt-in `POST /v1/agent-runs/{id}/commands` test shows where a delivered instruction lands.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                   |
| Agent Supervisor image                                                                                                                                                                                                                                                         | [§16.7](#167-agent-supervisor-and-runtime-adapter-net), [§6.2](#62-what-talks-to-what), [§17](#17-security-and-managed-egress)                                                                                                                                          | PoC — `images/supervisor` compiles the host once, as a self-contained single-file binary on a digest-pinned `runtime-deps` base, for amd64 and arm64; it runs non-root, fails closed with no Control Plane configured, and reads its bearer token from a mounted file rather than the environment. No agent image contains it, so the agent process shares no PID namespace or environment with the Control Plane client ([ADR-0044](docs/adr/0044-supervisor-is-a-separate-image.md)). Gated by `scripts/m0/verify-supervisor-image.sh`. Its `Bridge` transport reaches Pi through the agent container's loopback bridge ([ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)); [`examples/pod-loopback`](examples/pod-loopback) runs the two-container shape with Docker's namespace sharing. The assigned-mode lease hand-over and the Kubernetes Job are not deployed ([#87](https://github.com/forge-fleet/forge-fleet/issues/87), [#74](https://github.com/forge-fleet/forge-fleet/issues/74)).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| EgressProfile CRD (`forgefleet.io/v1alpha1`) and catalogue manifests                                                                                                                                                                                                           | [§12.1](#121-agent-definition-proposed-crd--json), [§18](#18-egress-profiles-and-credentials)                                                                                                                                                                           | Designed — CRD YAML and 11 profile manifests in `deploy/`; no reconciler or controller exists                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| Egress proxy chart (`charts/forgefleet-egress`)                                                                                                                                                                                                                                | [§17](#17-security-and-managed-egress), [§18](#18-egress-profiles-and-credentials)                                                                                                                                                                                      | PoC — deny-by-default Squid Deployment + ClusterIP Service + chart-owned NetworkPolicies, digest-pinned and non-root; `make egress-chart-check` asserts the rendered properties and boots the base config to show it denies with no compiled ACL. Serves one designated policy; per-workload identity, the reconciler, and any cluster deployment do not exist                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| Platform foundation Helm chart (`charts/forgefleet`)                                                                                                                                                                                                                           | [§13](#13-build-services-and-deployment), [§17](#17-security-and-managed-egress)                                                                                                                                                                                        | Designed — namespaces, Pod Security, quotas, default-deny networking templates; not deployed or verified                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| Kubernetes Job/PVC/NetworkPolicy, `activeDeadlineSeconds`, `registries.yaml`, `buildctl-daemonless.sh`                                                                                                                                                                         | [§13](#13-build-services-and-deployment), [§14](#14-registry-browser-and-artifacts), [§16.8](#168-kubernetes-lifecycle), [§17](#17-security-and-managed-egress), [§18](#18-egress-profiles-and-credentials)                                                             | Real                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| Control Plane observability: `/metrics` counters from durable tables and OpenTelemetry traces with the one attribute allowlist                                                                                                                                                 | [§16.11](#1611-events-and-observability), [§19.2](#192-observability-and-operations)                                                                                                                                                                                    | PoC — `GET /metrics` reports runs by state, command-delivery status, lease ends split into expiry versus release by `EndedAt = ExpiresAt`, cleanup status, cleanup lag only for a completed reclaim, and the event-row total, each a single `GROUP BY`/`COUNT(*) FILTER` over a durable table (indexed by the `AddObservabilityIndexes` and `AddMetricsGroupingIndexes` migrations) so two instances agree on every durable family, plus queue age as `now − min(CreatedAt)` over `Pending` runs, which is relative to the scraping host's clock; `agent_runs.CleanupCompletedAt` (migration `AddRunCleanupCompletedAt`) records the instant cleanup succeeded; `GET /metrics` is a platform-wide read gated by a `metrics` capability (an unauthenticated scrape is `401`, a missing capability `403`), as [ADR-0033](docs/adr/0033-worker-list-is-a-platform-wide-read.md) decided for the worker list; `Contracts.Observability.ObservabilityAttributes` is the one allowlist behind both span attributes and metric labels, and tracing is OTLP-only when `ControlPlane:Observability:OtlpEndpoint` is set. Steering latency, finalization time, checkpoint ratio, tokens, overshoot, and orphan resources are **not derivable yet** and documented as such in [docs/observability.md](docs/observability.md).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
