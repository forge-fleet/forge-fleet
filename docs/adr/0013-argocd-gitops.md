# ADR-0013: Argo CD as the reference GitOps controller

|             |                                                                                                                                                                                                                                                                                                                           |
| ----------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Proposed (design only — nothing deployed)                                                                                                                                                                                                                                                                                 |
| **Date**    | 2026-12-01                                                                                                                                                                                                                                                                                                                |
| **Spec**    | [§3 Required properties](../../SPEC.md#3-required-properties) · [§6 System context](../../SPEC.md#6-system-context) · [§19.2 Operations](../../SPEC.md#192-observability-and-operations) · [§21 Roadmap](../../SPEC.md#21-roadmap) · [§22 Repository layout](../../SPEC.md#22-repository-layout-and-engineering-approach) |
| **Related** | [ADR index](README.md) · [ADR-0002 sandbox runtime](README.md) · [ADR-0005 policy ownership](README.md) · [Infrastructure management](../architecture/infrastructure-management.md) · [Local macOS/K3s guide](../guides/local-macos-k3s.md) · [AGENTS.md](../../AGENTS.md)                                                |
| **Verification** | Nothing yet — Proposed. The gate is the P2 exit condition in [infrastructure management §14](../architecture/infrastructure-management.md#14-implementation-roadmap) |

## Context

[SPEC §21](../../SPEC.md#21-roadmap) gates M5 on an external user installing the platform
independently, and [§19.2](../../SPEC.md#192-observability-and-operations) requires a Helm
installation with versioned configuration and a backup runbook. Neither says who applies the
long-lived Kubernetes objects after the first install. Without that answer, drift is unmanaged and
the bootstrap script becomes the source of truth by accident.

Two constraints shape the decision. First, [SPEC §8](../../SPEC.md#8-trust-boundaries) makes the
worker trusted for reconciliation but forbids agents any administrative authority, so whatever
applies static security objects must sit outside the worker's permission set. Second, the security
objects are themselves the enforcement boundary ([SEC-02, SEC-03](../../SPEC.md#17-security-and-managed-egress)):
a controller that can rewrite admission policy or NetworkPolicy is part of the trusted base, not a
convenience.

The installation design in
[docs/architecture](../architecture/infrastructure-management.md) depends on one controller that
reconciles the static security layer. That dependency is architectural, not cosmetic: it decides who
may change admission policy and NetworkPolicy. This ADR records the choice so it stops being an
implicit assumption of a design document.

## Decision

**Argo CD is the reference GitOps controller.** It reconciles the L1 layer in
[infrastructure management §2](../architecture/infrastructure-management.md#2-architecture-and-trust-boundaries):
long-lived namespaces, admission policy, the egress proxy deployment and base ACL, the registry, the
worker, and observability. The worker reconciles only L2 (per-workspace resources), and never
Argo CD's own applications or the security project.

**Charts stay plain Helm.** Everything ships as Helm charts under `charts/`
([SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach)); Argo CD renders them.
No workload manifest carries an Argo CD-only construct (Application CR, sync-wave annotation) in the
chart itself — those belong to the Argo CD manifests in `infrastructure/gitops/argocd/`, so the same
charts also install into an existing cluster that has no GitOps controller.

**Two repositories, one owner per object.** The public product repository holds templates and
defaults; a private `forge-fleet-ops` repository holds the installation's desired revisions,
overrides, and policy. A single Kubernetes object has exactly one owner of desired state
([infrastructure management §6](../architecture/infrastructure-management.md#6-ownership-and-source-of-truth)),
because a Control-Plane-owned revision and a Git-owned object reconciled by two controllers is the
conflict [ADR-0005](README.md) exists to settle.

**Argo CD is administrative.** Its namespace, credentials, and repository access are high-trust.
The root application and the security project are never delegated to the worker, and agents have no
path to either ([SPEC §9.1](../../SPEC.md#91-command-authorization-and-precedence)).

**Automated prune is off at install.** Self-heal is on, prune is off until ownership and backup are
verified, because a prune that removes a namespace, PVC, or CRD is not recoverable from Git alone.

## Consequences

Easier: drift in static security objects is corrected automatically, and the promotion path becomes
a reviewed pull request against the ops repository rather than a procedure someone remembers.

Harder: Argo CD is now part of the trusted base and must itself be patched, backed up, and audited.
`Healthy`/`Synced` is an Argo CD health judgement and does **not** attest security — worker readiness
stays a separate fail-closed gate. Secrets need a verified SOPS or external-store integration;
decryption is not built in. Self-heal will revert manual emergency edits, so break-glass procedure
must include explicit sync suspension.

Unverified: whether Argo CD on ARM64 K3s inside a 24–32 GiB VM fits alongside registry, BuildKit, and
concurrent attempts. That is a resource measurement, not an architectural doubt.

## Verification

Nothing tests this yet; the decision is Proposed. When implemented, the checks are the P2 exit
condition in [infrastructure management §14](../architecture/infrastructure-management.md#14-implementation-roadmap):
a repeatable sync, recovery from deliberate drift, and no ownership conflict between a Control-Plane
revision and a Git-owned object. The security acceptance list in
[§13](../architecture/infrastructure-management.md#13-security-acceptance-criteria) is the wider
gate this decision must not weaken.
