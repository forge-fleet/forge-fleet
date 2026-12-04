# ADR-0001: .NET modular monolith with `Contracts` as the shared boundary

|             |                                                                                                                                                                                                                                                                      |
| ----------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Accepted                                                                                                                                                                                                                                                             |
| **Date**    | 2026-12-01                                                                                                                                                                                                                                                           |
| **Spec**    | [§3 Required properties](../../SPEC.md#3-required-properties) · [§6 System context](../../SPEC.md#6-system-context) · [§8 Trust boundaries](../../SPEC.md#8-trust-boundaries) · [§22 Repository layout](../../SPEC.md#22-repository-layout-and-engineering-approach) |
| **Related** | [ADR index](README.md) · [ADR-0006 runtime adapter](README.md) (open) · [Dev setup](../dev-setup.md)                                                                                                                                                              |
| **Verification** | `dotnet build ForgeFleet.sln -warnaserror` and `dotnet test ForgeFleet.sln`; the [Contracts unit tests](../../tests/unit/ForgeFleet.Contracts.Tests) exercise the state machine, precedence, and budget rules. The dependency-free rule is a review gate, not a build error — nothing fails the build when a `PackageReference` is added to [Contracts](../../src/ForgeFleet.Contracts/ForgeFleet.Contracts.csproj) |

## Context

The platform spans two hosts with different trust levels ([SPEC §6](../../SPEC.md#6-system-context),
[§8](../../SPEC.md#8-trust-boundaries)): .NET processes on a trusted cloud host, and
untrusted agent workloads plus trusted controllers inside a single K3s cluster.

Both sides need to agree on the same domain vocabulary — run states, commands, budgets —
and on the same runtime adapter interface. If the two sides each define their own copy,
the state machine described in [SPEC §11.2](../../SPEC.md#112-agentrun) silently forks and
the fencing rules in [§11.3](../../SPEC.md#113-leases-and-fencing) stop meaning anything.

[SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach) asks for "a modular
monolith with clear trust boundaries, plus separate processes for functions that hold
sensitive credentials where necessary". [§3](../../SPEC.md#3-required-properties) adds that
the control plane's language is independent of the project language and the agent image,
so this decision constrains no repository that Forge Fleet operates on.

## Decision

One solution, [ForgeFleet.sln](../../ForgeFleet.sln), laid out as described in
[SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach), with these
projects. Folder name equals assembly name.

| Project                                                            | Role                                                        | Trust                                     |
| ------------------------------------------------------------------ | ----------------------------------------------------------- | ----------------------------------------- |
| [src/ForgeFleet.Contracts](../../src/ForgeFleet.Contracts)         | Domain model, state machine, adapter interface, event names | Shared, no I/O, no dependencies           |
| [src/ForgeFleet.ControlPlane](../../src/ForgeFleet.ControlPlane)   | Run/command API, scheduler, persistence                     | Trusted cloud                             |
| [src/ForgeFleet.LlmGateway](../../src/ForgeFleet.LlmGateway)       | Budget enforcement, reservations, metering                  | Trusted cloud, holds provider key         |
| [src/ForgeFleet.Worker](../../src/ForgeFleet.Worker)               | Lease acquisition, namespace lifecycle                      | Trusted cluster                           |
| [src/ForgeFleet.Workspace.Api](../../src/ForgeFleet.Workspace.Api) | Fixed-template workspace operations                         | Trusted cluster                           |
| [src/ForgeFleet.Workspace.Cli](../../src/ForgeFleet.Workspace.Cli) | Agent-facing `workspace` CLI                                | Untrusted side of the API                 |
| [src/ForgeFleet.Integrations](../../src/ForgeFleet.Integrations)   | GitHub App, Telegram                                        | Trusted, separate process for credentials |

`Contracts` is the only assembly referenced from both sides of a trust boundary. It is a
pure domain library: no logging, no HTTP, no database, no `PackageReference`. Everything
that touches the network or a credential lives in a process whose deployment can be
constrained separately, which is what makes the credential isolation in
[SPEC §17](../../SPEC.md#17-security-and-managed-egress) enforceable rather than
aspirational.

Shared source that is not a domain contract — currently
[src/Shared/LocalSettingsFileExtensions.cs](../../src/Shared/LocalSettingsFileExtensions.cs) and
[src/Shared/EndpointUrl.cs](../../src/Shared/EndpointUrl.cs) — is compiled into each host by path
rather than packaged, so it can never be reached from the agent-facing assemblies. See
[dev setup](../dev-setup.md). `EndpointUrl` belongs there because a rule about URL composition is
neither domain vocabulary nor I/O; both trusted hosts use it, and two copies would eventually
disagree — silently, by calling the wrong endpoint.

All package versions live in [Directory.Packages.props](../../Directory.Packages.props)
(central package management with transitive pinning), and all shared build properties in
[Directory.Build.props](../../Directory.Build.props). No `.csproj` contains a version
string; see [AGENTS.md](../../AGENTS.md) for the rule.

## Consequences

- The state machine of [SPEC §11.2](../../SPEC.md#112-agentrun) and the budget rules of
  [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting) are unit-testable without a
  database or a cluster. This is the reason the first implementation work landed in
  `Contracts` rather than in a host.
- A change to a shared contract is a single edit that breaks compilation on both sides
  rather than producing divergence at runtime.
- The monolith cannot be split along the same lines later without effort, but the
  assembly boundaries make that split mechanical rather than archaeological.
- `Contracts` must stay dependency-free. A reviewer should reject any `PackageReference`
  added to it; needing one is evidence the code belongs in a host.
- The project set is fixed by [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach);
  adding a project is an architectural change and needs its own ADR.

## Verification

`dotnet build ForgeFleet.sln -warnaserror` and `dotnet test ForgeFleet.sln`, both wired as
editor tasks in [.vscode/tasks.json](../../.vscode/tasks.json).

The [Contracts unit tests](../../tests/unit/ForgeFleet.Contracts.Tests) exercise the
[SPEC §11.2](../../SPEC.md#112-agentrun) state edges, the command precedence of
[§9.1](../../SPEC.md#91-command-authorization-and-precedence), the budget reservation and
reconciliation rules of [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting), and
the event names of [§16.11](../../SPEC.md#1611-events-and-observability).

This ADR records structure only. It does not claim that any acceptance criterion in
[SPEC §20](../../SPEC.md#20-acceptance-criteria) is met; per
[§27](../../SPEC.md#27-contract-status) the platform contracts remain `Designed` and the
runtime behaviors in [ADR-0006](README.md) remain unverified.
