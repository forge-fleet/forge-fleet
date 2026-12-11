# ADR-0028: The Worker provisions the attempt namespace from a fixed template, and reports what it did

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC scope), superseded in part by [ADR-0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md) — the attempt's peer set now includes the LLM Gateway |
| **Date**         | 2026-12-05                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| **Spec**         | [§6.1 What runs where](../../SPEC.md#61-what-runs-where) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§16.8 Kubernetes lifecycle](../../SPEC.md#168-kubernetes-lifecycle) · [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations) · [LC-13](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status)      |
| **Related**      | [ADR index](README.md) · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0021](0021-lease-lifecycle-and-expiry.md) lease lifecycle · [ADR-0023](0023-durable-agent-event-log.md) durable event log · [ADR-0025](0025-worker-registration-and-readiness.md) worker readiness · [ADR-0027](0027-run-deadline-reconciler.md) deadline reconciler · [ADR-0002](README.md) sandbox namespace templates (pending)                                                                 |
| **Verification** | [WorkspaceTemplateTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkspaceTemplateTests.cs) · [WorkspaceObjectRendererTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkspaceObjectRendererTests.cs) · [WorkspaceReconcilerTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkspaceReconcilerTests.cs) · [WorkerLoopWorkspaceTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkerLoopWorkspaceTests.cs) · [WorkspaceEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/WorkspaceEndpointTests.cs) |

## Context

[§6.1](../../SPEC.md#61-what-runs-where) puts one namespace per attempt in the cluster, and
[§16.8](../../SPEC.md#168-kubernetes-lifecycle) requires the workspace PVC to outlive the Job. Until this
change the Worker claimed a lease and created nothing: no namespace, PVC, quota, or network policy existed, so
M1's gate — "one Job completes reproducibly" — had nowhere for the Job to run. The Worked reconciler sketch in
[infrastructure management §10](../architecture/infrastructure-management.md#10-worker-reconciler-design-net)
names `WorkspaceReconciler` and its properties (deterministic names, owner metadata, idempotency, fenced writes)
but leaves three questions open:

1. **Who owns the namespace, and therefore what does the Control Plane record?** Creating a namespace is
   cluster-scoped. The Control Plane runs in the cloud and has no Kubernetes credentials; the Worker has them
   and none of the Control Plane's. So the *create* and *delete* must be the Worker's, while the *record* —
   `AgentRun.WorkspaceId`, `CleanupStatus` — must be the platform's, or a Worker's claim becomes the platform's
   fact.
2. **What makes a re-claim, a restart, or a second pass converge rather than duplicate?** The claim and the
   create are not one transaction: a Worker can die between them, and a later claim at a higher epoch can find a
   half-applied namespace.
3. **What does the Worker do when it cannot create a namespace?** The RBAC caveat in
   [infrastructure management §10](../architecture/infrastructure-management.md#10-worker-reconciler-design-net)
   is explicit that namespace creation cannot be constrained to a name prefix by native RBAC; a fallback to an
   existing namespace or `default` is the substitution [§19](../../SPEC.md#19-reliability-data-and-operations)
   forbids.

## Decision

### The Worker applies a fixed template; the Control Plane records the result

The Worker runs a `WorkspaceReconciler` (a `BackgroundService`'s work, driven from `WorkerLoop`) that, after a
claim and while it holds the lease, renders `WorkspaceDesiredState` from `WorkspaceTemplate` and applies it
through `IWorkspaceCluster`. The template is a pure function of the attempt id and the operator's
`Worker:Workspace` configuration — a namespace with `restricted` Pod Security labels, a token-less default
ServiceAccount, a workspace PVC, a `ResourceQuota`, a `LimitRange`, a default-deny NetworkPolicy, and an allow
policy that reaches ~~only the egress proxy and DNS~~. *([Superseded in part by ADR-0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md): the allow policy reaches the
LLM Gateway as a direct peer beside the proxy and DNS. The Gateway is not a destination through the proxy —
the attempt token is its credential and the Gateway enforces budget and model policy itself.)* There
is no arbitrary PodSpec, Secret, or manifest on this path, and the model refuses to render if a negative control
is missing.

The Control Plane gains a workspace surface: `PUT …/runs/{runId}/workspace` records the namespace the Worker
created, `PUT …/runs/{runId}/cleanup` records each reclaim step, and `GET …/cleanup` lists finished provisioned
runs whose namespace still needs deleting. This moves `CleanupStatus` ownership for a *provisioned* run to the
Worker, which alone can prove a deletion happened. A run that was never provisioned still has its cleanup
recorded by the deadline reconciler (`RunReconciler.Decide` returns `Cleanup` only when `WorkspaceId is null`),
because there is nothing to delete and leaving it `Pending` forever would be a lie of a different kind.

### Names are deterministic, and the apply is idempotent

`AttemptWorkspaceNames` derives the namespace as `ws-<sanitized attempt id>` and every object name from the same
input, bounded to a DNS-1123 label. `KubernetesWorkspaceCluster` reads each object, creates it when missing, and
replaces it with the desired one when it differs — including a namespace whose labels were edited, which is
corrected rather than left. A create that loses a race to a concurrent pass is a `409`, which converges. This is
what makes a retry, a restart, or a re-claim at a higher epoch produce the same namespace instead of a second
one.

A marker on the reconciler skips re-applying a workspace it already recorded at the same `(run, epoch)`. The
marker is derivable from the Control Plane's `WorkspaceId` and losing it costs one idempotent re-apply, so it is
the only in-process state here ([AGENTS.md](../../AGENTS.md) rule 4). A fresh claim at a higher epoch is a
different pair and is always re-applied.

### The fence is a lease heartbeat, and authority is proved before work

Between the render and the record, and again on each periodic convergence, the reconciler checks the fence: a
lease heartbeat whose verdict the Control Plane decides with `Lease.CheckWrite`, the same predicate the Worker
and the Control Plane already share ([ADR-0021](0021-lease-lifecycle-and-expiry.md)). A fenced or unconfirmed
beat stops the work before the next mutation and drops the lease, exactly as a fenced pull already does. No
second fencing rule is written.

Cluster authority is proved at startup, before the Worker registers or claims anything, by a
`SelfSubjectAccessReview` for every verb the apply and delete call — `get`, `create`, `update`, and `delete` on
namespaces, `get`/`create`/`update` on the namespaced objects — and by reading the configured StorageClass to
confirm its reclaim policy matches the configured one (a PVC cannot carry a reclaim policy itself, so a
mismatched class would reclaim or preserve a workspace against the operator's intent). The apply re-proves it
implicitly, where a `403`/`401` surfaces as `WorkspaceAuthorityDeniedException`. Either path stops the Worker
from claiming; it never falls back to an existing namespace, `default`, or a broader scope. That is the
fail-closed rule [§19](../../SPEC.md#19-reliability-data-and-operations) already applies to an unreachable
Control Plane.

### Cleanup is a real deletion, recorded step by step

When a run reaches `Finished`, `GET …/cleanup` offers its namespace to the Worker. Cleanup is not gated on
holding a lease: an idle Worker still has reclaim work, and holding it behind a claim would let finished
namespaces accumulate while the queue is empty. The Worker reports
`InProgress`, deletes the namespace (idempotent: an already-gone namespace is success), then reports `Succeeded`
— or `Failed` if the delete was refused or unreachable, which leaves the run a retry candidate for the next pass
and never touches its `Outcome`. This is [LC-13](../../SPEC.md#202-lifecycle-lc): the outcome is retained while
cleanup retries. The Control Plane applies each step only through `CleanupTransitions`, so a Worker cannot skip
`InProgress`.

## Consequences

Two different attempt ids always map to different names: the name carries a digest of the full id, because
sanitizing alone is lossy (`attempt_1` and `attempt-1` both collapse to `attempt-1`), and an existing namespace is
adopted only when its `forgefleet.io/attempt-id` label is this attempt's — the second line of defense against a
collision becoming a takeover.

A claimed run now has a namespace, a PVC, a quota, limits, and default-deny network policies — the place a Job
will run, created from a fixed template and deleted with a recorded cleanup. The Worker is the party with the
cluster authority, so its RBAC must include `get`/`create`/`update`/`delete` on namespaces, `get`/`create`/`update`
on the namespaced objects, and `get` on the configured StorageClass; the chart that carries them is
`charts/forgefleet-worker`, and `scripts/worker/verify-worker-rbac.sh` compares it with the Worker's own list. Namespace deletion does not delete registry blobs, so
[AC-08](../../SPEC.md#201-platform-ac) is not satisfied by this change, and PVC retention beyond the StorageClass
reclaim policy is out of scope.

The Worker's startup now depends on a resolvable Kubernetes configuration and a cluster that grants the
permissions above when `Worker:Workspace:Enabled` is true; it is off by default so a Worker pointed only at a
Control Plane still runs. The reconciler is not a generic controller: it applies no object a request supplies,
and the "correct an existing namespace" branch is limited to the template's own labels. Nothing executes in the
namespace yet — the Supervisor is the next issue — though the Worker now creates the attempt Job from the same
template when `Worker:Workspace:Agent:Enabled` is true, so the place is no longer empty by default but no Supervisor
runs in it.

## Verification

`WorkspaceTemplateTests` renders the desired state and asserts every negative control — restricted and complete
Pod Security labels, no automounted token, both policy types, only the proxy, Gateway, and DNS peers (the
Gateway peer is [ADR-0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md)'s amendment), a quota and
a limit range, and a DNS-valid namespace — and proves a downgraded Pod Security label fails `Validate`. The
Gateway peer is itself configuration (`Worker:Workspace:Gateway` `Namespace` and `Port`), never a baked-in
hostname, and an enabled workspace without it refuses startup rather than rendering a workspace that fails its
first model call (issue #88, SPEC §6.2, §17 SEC-03). Each assertion is written so removing the property fails
the test. `WorkspaceObjectRendererTests` asserts the same properties on
the Kubernetes objects the Worker actually sends. `WorkspaceReconcilerTests` proves a claim provisions once and a
second pass converges, a re-claim at a higher epoch re-applies the same namespace, a lost lease stops before the
record, an RBAC denial fails closed, a transient failure retries, and cleanup moves `InProgress → Succeeded` with
a `Failed` retry that leaves the outcome alone. `WorkerLoopWorkspaceTests` proves the loop provisions after a
claim and drops the lease when the apply is fenced. `WorkspaceEndpointTests` proves the Control Plane records the
namespace idempotently under the fence, refuses a live run's cleanup, applies only transitions the table allows,
and keeps a failed reclaim a retry candidate. A real K3s run and the Worker's RBAC manifests remain a separate,
opt-in check and a separate change, not `dotnet test`.
