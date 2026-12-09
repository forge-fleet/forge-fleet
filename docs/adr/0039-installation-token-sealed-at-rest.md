# ADR-0039: The installation token is minted at claim and sealed at rest so any instance can revoke it

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| **Date**         | 2026-12-09                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Spec**         | [§9.1 Command authorization](../../SPEC.md#91-command-authorization-and-precedence) · [§10 Data model](../../SPEC.md#10-data-model) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§18.1 GitHub token lifecycle](../../SPEC.md#181-github-token-lifecycle) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations) · [§20.2 LC-11](../../SPEC.md#202-lifecycle-lc)                                                                                                                                                                                                                                                 |
| **Related**      | [ADR-0010](0010-github-app-installation-tokens.md) the mint itself · [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) the LLM credential this mirrors · [ADR-0021](0021-lease-lifecycle-and-expiry.md) lease claim · [ADR-0027](0027-run-deadline-reconciler.md) the deadline reconciler · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project binding                                                                                                                                                                                                                                                                       |
| **Verification** | [GitHubTokenClaimTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/GitHubTokenClaimTests.cs) · [GitHubCredentialSealingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/GitHubCredentialSealingTests.cs) · [GitHubConfigurationTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/GitHubConfigurationTests.cs) · [SealedCredentialTests](../../tests/unit/ForgeFleet.Integrations.Tests/SealedCredentialTests.cs) · [GitHubTokenBrokerTests](../../tests/unit/ForgeFleet.Integrations.Tests/GitHubTokenBrokerTests.cs) · [GitHubRepositoryReferenceTests](../../tests/unit/ForgeFleet.Integrations.Tests/GitHubRepositoryReferenceTests.cs) |

## Context

[§18.1](../../SPEC.md#181-github-token-lifecycle) requires a one-hour installation token scoped to specific
repositories and permissions. [ADR-0010](0010-github-app-installation-tokens.md) built the mint as a one-shot
CLI and recorded, plainly, that it has "no broker and no revocation endpoint". Nothing called it from the lease
path, so a claimed run had no repository credential at all.

Two questions had no answer in the spec or the existing ADRs:

1. **Where does the mint happen, and how does the token reach the agent?** The same place [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md)
   put the LLM credential — at claim, in the `201` body, once — is the obvious answer, but the GitHub token
   is not the same kind of secret as far as revocation goes.
2. **How is the token revoked when the attempt ends?**

Question 2 is the hard one. GitHub has **no revoke-by-handle call**: `DELETE /installation/token` must be
authenticated *with the token being revoked*. Revocation therefore needs the plaintext, held by whoever
performs the revoke. The options are:

- Keep it in process memory (a "broker" singleton) and revoke by attempt id. This violates [AGENTS.md](../../AGENTS.md)
  rule 4 and [§7](../../SPEC.md#7-deployment-topology-and-sizing): only the instance that minted can revoke,
  and a restart silently degrades every revoke to the token's own one-hour TTL.
- Store it in plaintext. Simple, and directly contradicts [§10](../../SPEC.md#10-data-model) "secrets must not
  enter the audit log" and the issue's own criterion that the token enters no column.
- Store it **encrypted**, with the key outside the database.

## Decision

**The Control Plane mints the installation token at claim, returns it once in the `201` body, and keeps it
sealed in `control_plane.agent_runs`.** Sealed means AES-256-GCM under a key from configuration
(`Integrations:GitHub:TokenSealingKey`); the run row holds `GitHubTokenCiphertext` and
`GitHubTokenExpiresAt`, never the token. Any instance — and a restarted one — can open it to revoke, which is
what makes the revocation criteria of [#75](https://github.com/forge-fleet/forge-fleet/issues/75) satisfiable
at all. The state lives in PostgreSQL, as [§7](../../SPEC.md#7-deployment-topology-and-sizing) requires; there
is no broker singleton.

**The control plane is stateless; the sealed blob is state, not a cache.** Nothing is held in a process
field, so two instances behind a load balancer agree about which token a run holds, exactly as they already
agree about its lease and its budget. Losing the sealing key changes no *lifecycle* decision — the run still
ends, the token still lapses at its hour — it only makes an early revoke impossible, and that is logged
rather than hidden.

**Sealing is an envelope, not a column of raw ciphertext.** `v1.<base64(nonce | tag | ciphertext)>`: a version
prefix so a future algorithm change is a new format rather than a reinterpretation of rows, a fresh random
nonce per seal (GCM's one hard requirement), and an authenticated tag so a tampered or truncated value fails to
open instead of decrypting to something that looks like a token. `SealedCredential.TryOpen` reports failure as
a value, because a reader that throws on one unreadable row would fail a whole sweep.

**Mint and revoke go through one `IGitHubTokenBroker`, resolved by both hosts.** `ForgeFleet.Integrations`
owns the broker; the Control Plane references that assembly and the CLI resolves the same interface, so the
one-shot `issue` command and the claim path cannot drift into two implementations of the mint sequence. The
attempt's permissions are fixed in the broker — `metadata:read`, `contents:write`, `pull_requests:write`,
`checks:read` — not passed in by a caller, because a caller-supplied set is a set a caller can widen.

**A failed mint refuses the claim and leaves the run claimable.** The claim commits the lease first, as
[ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) established, then mints. A GitHub failure ends
the lease it just wrote, requeues a run that never left `Starting`, withdraws any credential already minted on
this claim (the LLM one included), and answers `503` with `reason: CredentialMintFailed`. The alternative
— grant the lease with the model credential and no repository credential — is a run that cannot do its work
and cannot say why.

**Revocation follows the terminal transitions, and a release — and it always happens after the commit.** A
`Terminating`, `Checkpointing`, or `Finished` transition commits the run change, *then* calls `DELETE
/installation/token`, then clears the sealed columns in a third short transaction when GitHub answers. The
ordering is deliberate: the LLM revoke can still abort its command, and an irreversible external call that ran
before a rollback would leave the row claiming a credential GitHub had already killed. An irreversible effect
goes last, as `ReleaseAsync` already does it.

A revoke GitHub cannot complete does **not** fail the transition — a `Kill` that waits on GitHub is the failure
[ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) already rejects — and the sealed columns then
stay set, so the reconciler selects the run through its GitHub retry clause on later passes and withdraws the
token when GitHub is reachable again. That is symmetric with the LLM credential, whose expiry is likewise kept
on a failed revoke. An envelope no key can open is the one exception: it is reported `Unrecoverable`, the
columns are cleared and no retry is attempted, because a revoke that can never succeed must not be retried
forever; that token lapses at its own expiry.

**A re-claim withdraws a previous token before minting another.** A lapsed lease requeues a run through
`ExpireLapsedLeasesAsync`, which never reaches `ReleaseAsync`, so a run can be claimable while its sealed column
is still set. Minting over it would leave two live credentials for one attempt and make the first unrevocable,
so the claim revokes the stale token first — revoke-before-mint, the rule
[ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) set for the LLM scope. A failed withdrawal is a
`503` and a requeue, never a second token.

**`Finalizing` keeps repository access.** This is the one place the GitHub credential deliberately differs from
the LLM credential: finalization still pushes the branch and opens the PR, so `Running → Finalizing` revokes
the ordinary LLM scope and leaves the installation token alone.

**Minting is off by default and the host refuses to start misconfigured.** `Integrations:GitHub:Enabled` is
false unless set; true makes the App id, a numeric installation id, the key path, an absolute API base, and a
32-byte sealing key all required, validated during host construction by a validator that names every missing
coordinate. Starting and answering each claim with a `503` is the silent degradation
[§19](../../SPEC.md#19-reliability-data-and-operations) rules out.

## Consequences

- **This is a deliberate, scoped exception to [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md)'s
  "the raw token is never persisted."** The LLM token stays one-shot: the Gateway can revoke by attempt id, so
  it has no reason to retain anything. The GitHub token cannot be revoked that way, so its sealed form is
  persisted. The exception is the `GitHubInstallationCredential` column and nothing else.
- A database reader, a backup, a replica, and a second service sharing the database see ciphertext. The
  Control Plane process must be able to open it, so a compromised process is a compromised token; that is the
  residual risk of any revocable-on-demand credential, and it is the same exposure as before, minus the
  plaintext-at-rest.
- **Rotation is out of scope.** A key change makes old rows not openable; they are reported `Unrecoverable`, the
  columns are cleared, and those tokens lapse. A `TokenSealingKeyRotation` field is not added until a rotation
  story exists, rather than shipping a half-built one.
- The repository binding is read from the task's current revision because a run does not yet carry its own
  snapshot ([#72](https://github.com/forge-fleet/forge-fleet/issues/72)). In the meantime a run whose `TaskId`
  is not a minted key — one created before intake minted keys — is treated as unbound and gets no token.
  #72 makes that lookup disappear.
- The Worker parses `InstallationToken` from the claim and carries it no further; it does not yet inject it
  into a runtime, because no adapter that needs one exists ([#79](https://github.com/forge-fleet/forge-fleet/issues/79),
  [#77](https://github.com/forge-fleet/forge-fleet/issues/77)). [§27](../../SPEC.md#27-contract-status) says so
  rather than implying a live path.
- Revoking a token mid-flight does not stop `git push` operations already authorized by GitHub's own
  acceptance; [§18.1](../../SPEC.md#181-github-token-lifecycle) accepts that with an hour-long TTL.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers and the real host:

- `GitHubTokenClaimTests.Claim_carries_an_installation_token_for_the_bound_repository` — a claim for a run
  with a repository binding returns the token, once.
- `The_installation_token_reaches_no_table_event_audit_row_or_log_line` — after the claim, every table
  (`agent_runs`, `agent_events`, `audit_events`, `commands`, `leases`, `task_revisions`) and every captured log
  line is searched for the token substring; only its sealed form is in `agent_runs`.
- `A_failed_mint_refuses_the_claim_with_503_and_leaves_the_run_claimable` — `503` with
  `reason: CredentialMintFailed`, the run back in `Pending` with no sealed token, and the next claim
  serves it.
- `Releasing_the_lease_revokes_the_installation_token_once` — exactly one revoke.
- `A_terminal_transition_revokes_the_installation_token` — a `Kill` revokes once and clears the column.
- `A_failed_revoke_keeps_the_seal_so_the_reconciler_can_retry_it` and
  `A_revoke_that_succeeds_after_a_failure_clears_the_seal_and_records_the_event` — a GitHub outage does not
  fail the terminal transition, the sealed columns survive it, and the next reconciler pass withdraws the
  token and appends `CredentialRevoked` with the GitHub scope.
- `A_finalize_keeps_the_seal_so_the_later_kill_can_still_revoke` and `A_rejected_command_leaves_the_seal_alone`
  — a transition that does not end repository access, and a command the applier refuses, both leave the seal
  untouched. Clearing on either would delete the only handle to a live token before any revoke ran.
- `A_failed_github_revoke_is_retried_on_a_run_already_past_its_terminal_transition` — the retry works on a
  `Finished` run whose LLM revoke already succeeded, so the pass has nothing to do but the GitHub withdraw.
- `A_release_whose_revoke_fails_keeps_the_seal_so_a_reclaim_withdraws_it_first` — a release does not clear the
  seal before GitHub answers, so a failed revoke stays recorded and the next claim withdraws it before
  minting another.
- `A_claim_whose_previous_token_cannot_be_withdrawn_keeps_the_seal_and_requeues` and
  `A_host_that_cannot_revoke_keeps_the_seal_and_records_nothing` — a withdraw that fails, and a host whose
  client cannot revoke at all, both keep the seal and append no `CredentialRevoked`. A clear after either would
  lose the only handle and let the next claim mint over a live token.
- `CredentialRecordRenderingTests` and `WorkerLeaseRenderingTests` — `LeaseClaim.Granted` and `WorkerLease`
  render `none`/`present`, never the token, so one debug line or failed assertion cannot publish it.
- `GitHubTokenBrokerTests.The_one_shot_command_resolves_through_the_shared_registration` — the command is
  constructible from the shared container, so its dependencies cannot drift from the Control Plane's. It does
  **not** read `Program.cs`, so nothing automatically catches a `Program` that stopped calling the shared
  registration; that remains a review obligation rather than a test.
- `A_run_with_no_repository_binding_claims_without_an_installation_token` — a run whose task names no
  repository gets a lease with no token and no mint.
- `GitHubConfigurationTests` — enabled without an App id or without a sealing key fails host construction and
  names the field.
- `GitHubCredentialSealingTests` — a minted token is returned once and stored only sealed; a sealed token opens
  to revoke and the plaintext reaches the broker; another key's envelope is `Unrecoverable`, not a throw; a
  rejected private key is a `Failed` mint rather than an escaped exception, so it cannot become a `500`; a task
  with no repository, and a URL the platform cannot scope, both answer without minting; and rendering a `Minted`
  outcome never prints the token.
- `SealedCredentialTests` — an envelope opens only under its own key, two seals differ, a tampered byte fails to
  open, and a 16-byte key is refused.
- `GitHubTokenBrokerTests` — the attempt permissions are the four the run needs and no more; the revoke reaches
  `DELETE /installation/token` with the token being revoked; a `401` is `AlreadyInvalid`; a `5xx` is
  `Unavailable`; the container yields one broker.
- `PostgresRunReconcilerStoreTests.ADisabledGitHubClient_LeavesTheSealAndRecordsNoCredentialRevoked` — a host
  whose client cannot revoke keeps a terminal run's seal and appends no `CredentialRevoked`, so a deployment
  with minting turned off cannot record a revoke it never made.
- `GitHubRepositoryReferenceTests` — a canonical URL yields the repository name and anything else is refused
  rather than guessed.

What these tests do not prove: that GitHub grants the token or accepts the revoke — the handler is a double
([ADR-0010](0010-github-app-installation-tokens.md) records the same gap); that a Worker or a real agent
presents it; and that a revoke stops work already in flight, which the one-hour TTL bounds instead.
