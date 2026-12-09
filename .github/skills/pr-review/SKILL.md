---
name: pr-review
description: >-
  Review a GitHub pull request in this repository and report findings. Use when asked to review
  a PR, re-review after fixes, or audit a branch against the spec and the accepted ADRs.
  Read-only — produces findings and never edits, commits, or pushes.
metadata:
  short-description: Read-only PR review that reports findings
---

# PR review

Review a pull request and **report findings**. This skill is read-only by design: it never fixes
anything, never commits, and never pushes. The person who wrote the code, or a separate implementation
task, applies the changes. A reviewer that edits its own findings destroys the evidence the review is
supposed to produce and makes "reviewed" and "changed" impossible to tell apart.

The deliverable is a review on the pull request: one summary body plus, in local mode, inline threads
anchored to the line each finding is about. [Posting][posting] says which shape each mode uses — the
procedure and the evidence rules are the same in both.

## Hard rules

These are not style preferences. Breaking one turns a review into a silent edit.

1. **Do not modify tracked files.** No `edit`, no `create`, no `dotnet format`, no `git apply`, no
   formatter or codemod that rewrites the working tree. The review reads the code; it does not change it.
2. **Do not commit, stage, amend, rebase, or push.** Not the fix, not "just the test", not a typo in the
   doc under review. The repository stays exactly as the PR head left it.
3. **Do not fix the finding, even in a scratch branch.** If you want to prove a test is weak, do it in
   a throwaway worktree (see [Proving a finding][proving-a-finding]). If you work in the reviewed
   checkout at all, remove every probe and revert every mutation before you post.
4. **Do not post anything except the review.** No issue, no PR comment outside the review, no label, no
   approval or request-changes as a proxy for "I fixed it". [Posting][posting] defines the one artefact
   per mode.
5. **Do not claim a fix.** A reviewer reports. "I changed X so Y now passes" is out of scope; the output is
   a finding that says what is wrong and, briefly, what would make it right.

If the user explicitly asks the reviewer to implement as well, stop and confirm that is a different task.
The default here is findings only.

## When to use

- "Review PR #N", "review this branch", "re-review after the fixes".
- A PR needs checking against [SPEC.md](../../../SPEC.md) and the [ADRs](../../../docs/adr/README.md).
- A PR was updated after review and the earlier findings need re-checking.

## Local mode and CI mode

One procedure, two ways to post it. Decide which mode you are in before step 1 — it changes what
counts as the gate and how the review leaves your hands.

| | Local mode | CI mode |
| --- | --- | --- |
| Started by | A person in a session | The [AI review prompt](../../prompts/ai-review.prompt.md), non-interactively |
| Reviewed SHA | `gh pr view --json headRefOid` | The checked-out head the workflow resolved |
| Gate | Run it yourself | Reuse the CI result when its SHA matches; otherwise run it and say which |
| Deliverable | One PR review with inline threads | One edited comment, no inline threads |
| Evidence rules | Identical | Identical |

You are in CI mode when `COMMENT_ID` and `REVIEW_MARKER` are set in the environment, or when the
run is non-interactive with `BASE_REF` and `PR_NUMBER` and no one to ask. Otherwise you are in local
mode. Everything below is mode-independent unless it says otherwise.

## When not to use

- Implementing or fixing a reported issue — that is normal work, not a review.
- A pure question about a file ("what does this do?") — answer it directly.
- `/security-review` or an explicit vulnerability hunt — run that path first; this skill does not replace it.

## Read the repository's rules first

The review is against this repository's own authority order, not against general taste:

- [SPEC.md](../../../SPEC.md) — requirements. A PR that contradicts a MUST is wrong even if the code is
  clean. SPEC wins.
- [docs/adr/README.md](../../../docs/adr/README.md) — an accepted ADR constrains the *how*. The policy
  in [When to write one][when-to-write-one] and
  [When a decision contradicts SPEC][when-a-decision-contradicts-spec]
  matter: an ADR may never contradict SPEC, and SPEC changes first.
- [AGENTS.md](../../../AGENTS.md) — non-negotiable rules, domain rules that are easy to get wrong,
  style, and the "do not claim a capability works unless something tests it" rule.

A finding that says "this is ugly" is noise. A finding that says "this contradicts
[§12.3][123-control-plane-api-agent-runs]" or "nothing tests this claim" is the job.

## Process

Follow the order. Each step exists because skipping it produced a wrong review somewhere.

1. **Read the change, not the description.** `gh pr view` and `gh pr diff` give the author's claims and
   the diff. Treat the PR body as a set of assertions to verify, not as context to trust. A body that says
   "347 passed" is a claim like any other. The body should follow
   [the pull request template](../../pull_request_template.md); a missing acceptance-criteria mapping or a
   missing gate result is itself a finding — the template asks for both, so an absent section is not a
   stylistic gap.
2. **Establish the gate.** CI mode: read the deterministic result for the reviewed head instead of
   re-deriving it. `gh pr checks` names the check but not the SHA it ran on, so ask the API — every run
   it returns belongs to the SHA you queried:

   ```bash
   head=$(gh pr view "$PR_NUMBER" --json headRefOid --jq .headRefOid)
   gh api "repos/$GITHUB_REPOSITORY/commits/$head/check-runs?per_page=100" \
     --jq '.check_runs[] | "\(.name)\t\(.conclusion // .status)\t\(.head_sha)"'
   ```

   Reuse "Build, test, format" when it is present and `success`; the review records which run it used.
   A `failure`, `cancelled`, or `timed_out` is the first finding. A check you cannot read, one on
   another SHA, and a run you did not do are **not verified**: say so in the final section. Never report
   an unreadable check as green, and never report an environment denial as a defect in the PR.
   Local mode: run it yourself, and chain the commands so a stale binary cannot read as green:
   ```bash
   dotnet build ForgeFleet.sln -warnaserror && dotnet test ForgeFleet.sln && dotnet format ForgeFleet.sln --verify-no-changes
   ```
   If any is red, that is the first finding and the rest is secondary. If they are green, say so — a green
   build means the findings are about behaviour, not compilation, and the review should say which.
3. **Trace the requirements the PR claims.** For every requirement the PR body cites, find the code and
   the test that prove it. "Proven by test X" is a claim: open X and check it would fail without the
   change. A test that passes for the wrong reason is worse than no test, because it is cited as evidence.
4. **Probe the uncovered paths.** Think about what the tests do *not* exercise: empty and oversized input,
   boundaries on both sides of a limit, unicode and control characters, concurrency, a clock that moves,
   a retry that arrives late, a second caller. Prove each with a throwaway probe rather than asserting it
   could fail (see below).
5. **Check the documentation against the code.** Comments and ADRs cite SPEC sections and describe
   behaviour. A comment that still states an old reason, or a spec line the code now contradicts, is a
   finding — the repository treats stale claims as bugs.
6. **Post the review** in the mode's shape from [Posting][posting]: local posts one review with inline
   threads; CI edits the one status comment. Summary body either way — severity order, the
   fixed/not-fixed picture, and what you could not verify.

## Proving a finding

A finding is only worth posting if it is demonstrated, not guessed. Prefer, in order:

1. **Read the code path and show it.** Quote the lines that make the bug reachable. Often enough.
2. **A throwaway worktree.** Add one at the reviewed SHA and work there, so the reviewed checkout is
   never touched:
   ```bash
   probe="$(mktemp -d)/probe"
   git worktree add --detach "$probe" <reviewed-sha>
   ```
   Write the probe test in that worktree, run it, record the observed status code or output — then
   `git worktree remove --force "$probe"`. Nothing was ever written to the tree under review, which is
   stronger than cleanup afterwards and is the only option that respects rule 1 when a test needs a
   source edit.
3. **A temporary mutation in that worktree**, to confirm a test is weak: re-introduce the old line,
   watch the "regression" test stay green, `git -C "$probe" checkout -- .`. This is how you prove a
   regression test does not pin its bug.

A probe that needs no edit (a `curl`, a `dotnet test` of an existing test, a read) can run in the
reviewed checkout. Anything that writes a tracked file goes in the worktree.

Never leave a probe, a scratch file, a worktree, or a reverted mutation behind. End every review with
`git status --porcelain` empty and `git worktree list` free of the probe. If the tree is dirty, you are
about to break rule 1.

## What to look for

Beyond the build gate, these classes of finding recur in this repository and are worth checking
deliberately:

- **Claim vs. proof.** The body asserts a requirement is met; the cited test does not fail without the
  change, or does not exist, or tests a different thing.
- **Boundaries.** A limit is validated on one side only, or a value the endpoint accepts fails deeper in
  (a column width, an index row size, a NUL byte, a JSON overflow).
- **Ordering.** A validation that runs before a lookup can turn an idempotent retry into a rejection, or
  reject a legitimate replay. Ask what the caller needs from a retry.
- **Spec drift.** The PR changes behaviour that a SPEC line, ADR, or code comment still describes the old
  way. Cross-check the diff against every doc it touches *and* the docs it should have touched.
- **Statelessness.** Any field, static, `IMemoryCache`, or `ConcurrentDictionary` holding request state is
  a bug ([AGENTS.md](../../../AGENTS.md) rule 4). Each read-modify-write must be one transaction.
- **Unproven capability.** [§27][27-contract-status] must stay honest: a row may not
  claim behaviour that nothing tests.
- **Explicit failure over silent substitution.** An unsupported mode, capability, or action must return an
  explicit error ([§16.3][163-steering-modes]), never a downgrade.
- **Persistence boundary.** A store that returns an EF class (`AgentRunRecord`, `CommandRecord`, …) is a
  finding: the row must be mapped to a domain type at the store's edge
  ([AGENTS.md][database-rules], SPEC §10).
- **A vocabulary turned into data.** A closed set (`AgentEventNames`, `AgentCommandType`, …) replaced
  by a lookup-table foreign key is a finding unless a measured query justified it and SPEC §10 changed:
  it removes the compile-time check, the exhaustive switch, and §27's verifiability
  ([AGENTS.md][database-rules]).
- **A silenced nullable.** A `!` on a domain or request member hides an invariant the compiler cannot
  see; prefer a pattern match or a closed result type
  ([AGENTS.md][style-rules]). EF `= null!` initializers are fine.
- **Schema contract.** A key typed `string` where this platform mints it, a missing foreign key, an
  index dropped or not recreated by a migration, or a required column added without a backfill is a
  finding rather than a style choice — each is a silent conversion or a failed migration on real data.

Do not list nits as findings. Prefer one real, proven defect over ten style opinions.

## Severity

Label each finding so the author can triage without reading the whole review:

| Label | Means | Examples |
| --- | --- | --- |
| **P1** | Wrong result, data loss, or a `500` where a `400` belongs | unhandled exception on accepted input, retry that mints a duplicate |
| **P2** | Correct but unbounded, unscoped, or contradicting a requirement | no project scoping, a cap that only exists in prose |
| **P3** | Documentation, dead comment, or an accuracy issue | a comment that states the old reason, a spec line not updated |

Order the review body P1 → P3. A review with no P1 should say so in the first line.

### A claim that a test is weak must be executed, not argued

"This test would still pass if the retry were removed" is a claim about behaviour, and it is the
easiest one to get wrong — reading a test's assertions does not tell you whether the *setup*
reaches the path under test. A pause, an interceptor, or a timing delay can make the exercised
branch look unexercised.

Prove it the only way that counts: **remove the behaviour, run the test, observe, restore.** If it
still passes, the finding is real and you can quote the run. If it fails, the test is good and
there is no finding. Do it in the probe worktree so the reviewed tree never changes.

The same rule applies to "nothing tests this". Absence is only demonstrable by searching for the
test and finding none, not by not having found it.

## Posting

Post in the shape your mode defines. The text guidelines below apply to both.

### Local mode — one review with inline threads

Use `gh` against the PR. The review is one call carrying the body and the inline threads; each thread is
anchored with `path`, `line`, and `side: "RIGHT"` for a line in the PR diff:

```bash
gh api repos/<owner>/<repo>/pulls/<n>/reviews --input review.json
```

`review.json` shape:

```json
{
  "event": "COMMENT",
  "body": "Summary in severity order, plus what is verified fixed.",
  "comments": [
    { "path": "src/…/File.cs", "line": 42, "side": "RIGHT", "body": "**P1 — title.**\n\nWhy it is wrong, and the evidence: the observed status, the failing case, the line that makes it reachable." }
  ]
}
```

Then verify what you posted: `gh api repos/<owner>/<repo>/pulls/<n>/comments` and count the inline
threads. A review that silently lost a comment looks complete and is not.

### CI mode — one edited status comment

CI cannot anchor inline threads: the workflow hands the reviewer one comment to own. Do not run
`gh pr comment` and do not create a review — the [AI review prompt](../../prompts/ai-review.prompt.md)
defines the exact body, including `$REVIEW_MARKER`, the verdict line, and the trailing run link. This
skill only supplies the findings; the prompt supplies the packaging.

- Edit the comment by `$COMMENT_ID`: `gh api "repos/$GITHUB_REPOSITORY/issues/comments/$COMMENT_ID" --method PATCH -F body=@<file>`.
- Write the body to a scratch file outside the checkout (CI sets `$REVIEW_MD`), never into the tree.
- Anchor each finding in prose — file and line in the text — because there is no diff thread to hang it on.
- Verify the PATCH response: it echoes the body you sent. A 200 with a truncated body is a lost finding.

### Text guidelines (both modes)

- **Lead with the evidence.** The observed status code, the test that stays green, the line number. A
  finding without evidence is an opinion. Keep the prose short ([Output][output-rule]): one claim per
  sentence, no restatement of the PR description, no preamble. The evidence is not prose and is not
  trimmed.
- **Say when something is fixed.** A re-review that only lists new problems hides that the author fixed
  the old ones; state what was verified and how.
- **Name the remedy, do not apply it.** "Resolve the deadline after the lookup" is a finding; editing the
  file is not this skill's job.
- **Anchor to the right line.** A finding on the line that needs to change, not on the nearest
  convenient line; an anchor on the wrong line reads as a different complaint.
- **Separate what you could not verify from what passed.** A sandbox denial, a missing runner tool, or a
  check on another SHA is "not verified", never "green".

## Cleanup

- Delete every probe and scratch file; remove the probe worktree (`git worktree remove --force`) and
  revert every temporary mutation.
- `git status --porcelain` must be empty and `git worktree list` must not name the probe. If either is
  wrong, fix it before finishing — the reviewer left the tree dirty, which violates the first hard rule.
- Leave the branch at the PR head, unstaged and uncommitted.

## Reporting back

Summarise in the session: the PR, the head SHA reviewed, the mode, what the gate showed and where that
result came from, the findings by severity, and what was verified fixed since the last review. Keep it
short; the detail lives in the posted review.

<!--
  Reference-style definitions. VS Code's prompt-file validator resolves an inline
  link target as a file path and keeps the fragment, so a target with a #anchor is
  reported as a missing file. Anchored links in a skill or agent file are therefore
  written in reference style; they still render as links on GitHub. Do not inline them.
-->

[proving-a-finding]: #proving-a-finding
[posting]: #posting
[when-to-write-one]: ../../../docs/adr/README.md#when-to-write-one
[when-a-decision-contradicts-spec]: ../../../docs/adr/README.md#when-a-decision-contradicts-spec
[123-control-plane-api-agent-runs]: ../../../SPEC.md#123-control-plane-api--agent-runs
[27-contract-status]: ../../../SPEC.md#27-contract-status
[163-steering-modes]: ../../../SPEC.md#163-steering-modes
[output-rule]: ../../../AGENTS.md#output-brief-prose-full-evidence
[database-rules]: ../../../AGENTS.md#working-with-the-database
[style-rules]: ../../../AGENTS.md#style
