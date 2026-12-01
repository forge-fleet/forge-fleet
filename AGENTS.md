# AGENTS.md

Guidance for AI agents and new contributors working in this repository.

**Read [SPEC.md](SPEC.md) first.** It is the source of truth for requirements. This file
only covers how to work in the codebase; it does not restate the specification.

Architectural decisions are recorded in [docs/adr](docs/adr/README.md). If a decision here
conflicts with an accepted ADR, the ADR wins and this file is wrong.

## Current state — read this before writing code

The repository is a **skeleton**. Do not assume a feature exists because the spec
describes it.

| Area                           | Actual state                                                                                                                           |
| ------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------- |
| `src/ForgeFleet.Contracts`     | **Real.** Domain model, state machine, budget accounting, adapter interface. Unit-tested.                                              |
| `src/ForgeFleet.ControlPlane`  | Command submission (`POST /v1/agent-runs/{id}/commands`) persisted in PostgreSQL with a transactional outbox. Development-only JWT authentication; no production issuer/authorization, scheduler, run creation, or outbox consumer. |
| `src/ForgeFleet.LlmGateway`    | Stub. `healthz` and `501` only. Reads provider config; no proxy, no metering.                                                          |
| `src/ForgeFleet.Worker`        | Stub. Idles forever. No leases, no Kubernetes.                                                                                         |
| `src/ForgeFleet.Workspace.Api` | Stub. `501` everything.                                                                                                                |
| `src/ForgeFleet.Workspace.Cli` | Stub. Prints help.                                                                                                                     |
| `src/ForgeFleet.Integrations`  | Stub. Prints a line.                                                                                                                   |
| Deployment                     | **None.** No Dockerfile, no Helm chart, no manifests.                                                                                  |

SPEC §27 tracks contract status. Keep it honest: **do not claim a capability works in
documentation, comments, or commit messages unless something tests it.**

## Layout

```
src/ForgeFleet.Contracts      shared domain; no I/O, no PackageReference
src/ForgeFleet.ControlPlane   trusted cloud: run API, scheduler, persistence
src/ForgeFleet.LlmGateway     trusted cloud: budget enforcement, metering
src/ForgeFleet.Worker         trusted cluster: leases, namespace lifecycle
src/ForgeFleet.Workspace.Api  trusted cluster: fixed-template workspace operations
src/ForgeFleet.Workspace.Cli  agent-facing CLI
src/ForgeFleet.Integrations   GitHub App / Telegram; separate process for credentials
src/Shared                    source files compiled into hosts, not a package
tests/unit/                   xUnit
```

Folder name matches the `.csproj` name. Add new projects accordingly.

## Build and test

```bash
dotnet build ForgeFleet.sln -warnaserror
dotnet test ForgeFleet.sln
dotnet format ForgeFleet.sln --verify-no-changes
```

All three must be clean before you call work done. Build output goes to `artifacts/`.

CI runs the same three commands — with coverage collected — on every pull request and on
every push to `main`, so a green local run means a green pipeline. The gate lives in
[.github/workflows/ci.yml](.github/workflows/ci.yml); change both together or not at all.

## Non-negotiable rules

1. **No package versions in any `.csproj`.** Versions live only in
   [Directory.Packages.props](Directory.Packages.props). Add a `PackageVersion` there,
   then reference the package without a version.
2. **`ForgeFleet.Contracts` stays dependency-free.** No `PackageReference`, no logging,
   no HTTP, no database. If you need a dependency, the code belongs in a host project.
3. **No secrets in the repository.** `appsettings.local.json` files are gitignored.
   Put local values in the owning project's `appsettings.local.json` (one file per
   project, only the keys that project needs) or in user-secrets; see
   [docs/dev-setup.md](docs/dev-setup.md). Never print a key, echo it in an endpoint, or
   log it.
4. **The upstream model key never reaches an agent.** Agents get an opaque
   attempt-scoped token (SPEC LLM-01). Do not shortcut this "just for the PoC".
5. **Security properties are not deferred.** SPEC §21: minimum security from day one.
6. **Do not silently substitute behavior.** An unsupported steering mode, capability,
   or action returns an explicit error (SPEC §16.3). Never downgrade quietly.

## Domain rules that are easy to get wrong

These are implemented in `Contracts` and enforced by tests. Consult the code rather than
re-deriving them:

- **State transitions** are a closed table (SPEC §11.2). `AgentRun.TryTransition` returns
  `false` rather than throwing, so a duplicate delivery is a no-op, not a crash.
- **`Outcome` and `CleanupStatus` are separate from `State`** on purpose: a run can be
  `Finished` while cleanup is still `Failed` and retrying.
- **`Paused` accepts steering but not ordinary LLM work.** A paused run has confirmed
  cessation of new turns.
- **Steering is rejected once `Finalizing` begins.** `Kill` outranks everything except a
  terminal run (SPEC §9.1).
- **Budget thresholds use committed usage** (actual + outstanding reservations), so an
  in-flight request cannot slip past a limit unnoticed.
- **Unknown usage is never treated as free.** It is held at the reserved amount and
  surfaced through `UnknownInputTokens` / `UnknownOutputTokens`.
- **`Accepted` means persisted, not executed.** `Applied` means the adapter applied the
  instruction, not that the agent complied.

## When adding a feature

1. Find the requirement ID in SPEC.md and cite it in the code comment where the rule
   lives.
2. Put shared vocabulary and invariants in `Contracts`, with tests.
3. Put I/O in the owning host project.
4. Update the §27 status table **only** when the behavior is actually tested.
5. Write an ADR in [docs/adr](docs/adr) for architectural decisions. Supersede, do not
   rewrite, prior ADRs.

## Design principles

Follow **SOLID**, **DRY**, and **KISS**. They are the default, not an optional style
preference.

- **Single responsibility.** One reason to change per type. `RunBudget` does accounting,
  `AgentRunTransitions` owns the transition table — do not grow a type into a second job
  because it is convenient.
- **Open/closed.** Extend behavior through the adapter boundary
  ([`IAgentRuntime`](src/ForgeFleet.Contracts/Runtime/IAgentRuntime.cs)) and advertised
  capabilities, not by editing every caller of an existing type.
- **Liskov substitution.** Any `IAgentRuntime` implementation must honour the documented
  contract, including returning an explicit rejection rather than silently substituting
  a mode (SPEC §16.3).
- **Interface segregation.** Keep interfaces narrow enough that an adapter can implement
  what it really offers. No adapter should be forced to stub a method it cannot support.
- **Dependency inversion.** Hosts depend on `Contracts` abstractions. `Contracts` depends
  on nothing — see rule 2 above.
- **DRY where the knowledge is shared, not where the code merely looks alike.** Duplicate
  a rule when two contexts genuinely differ; factor it out when a single change must
  reach both places. Copy-paste that must be edited in lockstep is the bug DRY prevents.
- **Keep it simple.** Choose the smallest design that satisfies the requirement and the
  constraints in this file. No speculative abstraction, no layer that exists only to pass
  a call through, no configurability nobody asked for. If a plain method or a closed
  table does the job, prefer it over a pattern. Complexity must be justified by a
  requirement — cite it when it is.

## Style

- File-scoped namespaces, 4-space indent, `var` where the type is apparent. Enforced by
  `.editorconfig`.
- Comment only what needs clarification — typically *why* a rule exists and which SPEC
  section mandates it. Do not narrate obvious code.
- Prefer `await` over blocking calls (`RunAsync`, not `Run`).
- No nested ternaries.
- **One type per file.** Each file declares exactly one top-level type, and its name
  matches the file name. Never group several enums, records, or classes in one file
  —
  split them, even when they are closely related. Nested types and private helpers
  inside a type are fine; multiple top-level types are not.

## Cross-linking

Every document in this repository is reachable from every other document that depends on
it. When you write or edit a doc, link — do not just name.

- **Link outward, not inward.** A document links to what it depends on: its spec sections,
  the code it describes, and the ADRs that constrain it. Do not try to keep back-links in
  every other file; that rots immediately.
- **Never write a bare path in prose.** `src/ForgeFleet.Contracts` is a hint; a link is a
  destination. Same for SPEC sections: link `[§11.3](SPEC.md#113-leases-and-fencing)`
  rather than writing "SPEC §11.3".
- **Cite requirement IDs as links** the first time they appear in a section. After that,
  plain text is fine.
- **Every ADR** ends with `Spec`, `Related`, and `Verification` rows in its header table,
  and links its own tests. Use [docs/adr/0001](docs/adr/0001-dotnet-modular-monolith.md) as
  the template.
- **Docs point at code; code points at spec.** Source comments cite the rule's spec section
  by number (a code comment cannot carry a working relative link — use `SPEC §11.2`), while
  docs carry real links.
- **Check before you finish.** Relative links must resolve from the file's own directory;
  SPEC anchors must match the generated heading anchors.

### Anchor format

SPEC headings become anchors by lowercasing, dropping punctuation, and hyphenating spaces.
`### 15.2. Gateway MUSTs (lifecycle accounting)` becomes
`#152-gateway-musts-lifecycle-accounting`. Numbers run into the next word with no
separator, which is the easy part to get wrong.

## Editor integration

`.vscode/tasks.json` provides `build` (default, warnings-as-errors), `build:fast`,
`test` (default), `format:verify`, `format:fix`, and `clean`.

`.vscode/launch.json` launches each host directly from `artifacts/bin/<project>/debug/`.
Those paths depend on `ArtifactsPath` in [Directory.Build.props](Directory.Build.props);
if you change the output layout, update the `program` fields too. Launch configs use
`Development` so `appsettings.local.json` loads, and set `cwd` to the project directory
because the file is resolved relative to it. Supply local keys per project in that
project's `appsettings.local.json` ([docs/dev-setup.md](docs/dev-setup.md)).
