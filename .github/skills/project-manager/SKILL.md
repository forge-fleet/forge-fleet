---
name: project-manager
description: Decide what this repository should build next, write the issues, and record which issue blocks which with GitHub's native issue dependencies. Use when asked to plan work, pick the next five issues, groom the backlog, or add a blocking relationship between issues.
metadata:
  short-description: Plan the backlog and record what blocks what
---

# Project manager

The job is to turn [SPEC.md](../../../SPEC.md) and the current code into a small, ordered set of
issues. Each issue is a **user story with acceptance criteria**, and every field GitHub can carry —
type, milestone, label, project, priority — and every blocking edge is set on the issue itself. An
issue is a ticket, not an essay: it says who wants what and how we will know it arrived.

This skill covers three things and refuses a fourth:

1. **Decide** what is next, from the spec and the code.
2. **Write** each issue as a user story whose acceptance criteria an implementer can work against.
3. **Order** the issues with milestones and GitHub's native dependencies, so the graph shows what is
   blocked and where it sits.
4. It does not decide *what* to build — that is the SPEC's job. If the spec does not say it, the skill
   proposes a SPEC edit rather than inventing a requirement inside an issue.

## Plan, then file

The two are separate requests, and treating them as one is what produces duplicate issues when a
field write fails halfway.

1. **Plan.** "Pick the next five issues", "what should we build next", "groom the backlog" produce a
   ranked draft **in the session**: title, role and outcome, milestone, proposed dependencies, and what
   you rejected. Nothing is written to GitHub. Confirm the draft before filing it.
2. **File.** "File it", "create the issues", "open them" — only now does anything reach GitHub. Filing
   runs in two passes, in this order, because the passes fail differently:
   - **Pass 1 — create every issue** with `gh issue create`, with the fields it can set. Record the
     number from the printed URL in a table in the session (draft row → issue number) **before the next
     command**. The URL is the only evidence the issue exists: if the command failed and printed none,
     treat it as not created and check `gh issue list` before retrying, rather than creating a second
     copy.
   - **Pass 2 — apply what the create could not**: `--project`, `gh project item-edit --field
     Priority`, and any dependency edge whose blocker number did not exist at create time. Then read
     every issue back and compare against the draft.
3. **Resume, do not restart.** If a pass fails — most often `403` on the project scope — the numbered
   table is the state. Finish the current issue, report the failure with the specific missing scope,
   and on the retry start from the table: never re-create an issue whose number you already hold. A
   Projects permission error is not a reason to file the set again.

A create with no `--project` that later cannot be added is still a filed issue with one missing field.
Say so explicitly in the report; do not silently drop the field and do not delete and re-create the
issue to "fix" it.

## Hard rules

1. **A user story, not a rationale.** The body opens with
   `As a <role>, I want <capability>, so that <value>` and continues with acceptance criteria. There is
   no "Why this is next" section and no argument for priority. If the work is next, the milestone and
   the dependency edge already say so; a paragraph restating them is stale the moment one of them
   changes.
2. **Evidence lives in the acceptance criterion, not in an argument.** A claim that something is
   missing is still worth proving — name the endpoint, state transition, or file the criterion
   exercises. "`IAgentRuntime` returns an explicit capability refusal" is a criterion; "the adapter
   layer is a declaration with no implementation" is a preamble nobody needs.
3. **Do not over-claim status.** [§27][27-contract-status] is the only place
   that says what exists. An issue may make a `PoC` row true; it does not get to call a row
   `Implemented` because the issue was filed.
4. **Never fabricate a link.** Every relative link resolves from the file's own directory, every
   `SPEC.md#anchor` matches the generated heading anchor, and every `#N` issue reference points to an
   issue that exists.
5. **No dependency that is only a preference.** See [Blocking][blocking]. A wrong block serializes
   work that could have run in parallel and hides the real critical path.
6. **Set every field the issue view shows.** A story with an empty type, milestone, or relationship is
   an unfinished ticket. See [Fields][fields-the-issue-view-is-the-ticket].
7. **Re-verify what you set.** The command exiting `0` is not proof; read the issue back and compare.
8. **Size it before you write it.** If the work may not fit one pull request, start the
   [Solution Architect](../../agents/solution-architect.agent.md) and file one issue per slice it
   returns. Splitting an invariant is worse than a large issue — see [Sizing][sizing-before-you-write].

## Reading the repository before writing anything

Reading is the expensive phase, so read in this order and stop when the design is clear
([AGENTS.md](../../../AGENTS.md) "Working rhythm").

| Source | What you take from it |
| --- | --- |
| [§21 Roadmap][21-roadmap] and [§21.1 order][211-lifecycle-implementation-order] | Which milestone is being worked on, and the intended sequence inside it |
| [§27 Contract status][27-contract-status] | What actually exists versus what is designed — the honest starting point |
| [§20 Acceptance criteria][20-acceptance-criteria] | Which AC/LC rows a piece of work would make provable |
| [ADR index](../../../docs/adr/README.md) | Decisions already taken; do not reopen one with a new issue |
| The code the change touches | Never plan against a file you have not opened |
| `gh issue list --state all` | What was already built, so you do not re-file a closed issue |

Read those six sources **once each**, and stop. A whole `ADR index` is one read, not four
`sed` ranges; a SPEC section is one `sed -n` of its range. Do not read a sibling issue to
"understand the area" — a ticket you are not filing is a different task, and four of them is how a
planning session spends its context before writing one issue. The eight-call checkpoint in
[AGENTS.md](../../../AGENTS.md#working-rhythm-settle-the-design-then-write) applies here too: at
eight calls, either draft the issues or name one question and the single read that answers it.

Then answer, in one sentence each, before writing a ticket:

- **Who is the user, and what do they want?** Pick one role from [SPEC §9][9-roles-and-authorization]
  (`Owner`, `PM`, `Developer`, `QA`, `Worker`) or [§2][2-users]
  (the solopreneur, the platform engineer, the small team). "The platform" is not a role.
- **What would prove the story arrived?** A test, a gate, a request that now returns a different
  answer. If nothing would prove it, the acceptance criteria are too vague to file.
- **What is the smallest version that is still honest?** Cut the parts that need a cluster, a
  provider, or an adapter that does not exist, and list them in *Out of scope*.
- **Is it bigger than one pull request?** If the answer is not obviously "no", start the
  [Solution Architect](../../agents/solution-architect.agent.md) before writing anything. See
  [Sizing][sizing-before-you-write].

## Sizing before you write

An issue that names several unrelated outcomes produces a pull request nobody can review. Decide the
size before the issue is filed: if the work might not fit one PR, start the
[Solution Architect](../../agents/solution-architect.agent.md) as a subagent with **the issue draft,
the SPEC sections it cites, and the code paths it touches**. If it returns `ONE PR`, file one issue.
If it returns `INSUFFICIENT CONTEXT`, supply the input it names and ask again — do not read that as a
`ONE PR`, and do not file a large issue because an estimate was unavailable.

The architect owns the method — the five counts, the invariant that keeps work whole, the split
rules. Do not restate them here; pass it the inputs and read its answer.

A large issue is acceptable when the size was checked and an invariant keeps it whole, not when
nobody asked.

## Issue anatomy

Every issue body has three parts: the story, the criteria, then what is excluded. Nothing else goes
in the body — ordering belongs in the dependency graph, and status belongs in
[§27][27-contract-status].

````markdown
## User story

As a **<role>**, I want **<capability>**, so that **<value the role gets>**.

## Acceptance criteria

- [ ] <an observable outcome — a status code, a state transition, an event, a negative control>
- [ ] <the second one; each must fail before the change and pass after it>
- [ ] <name the test file or class where the check will live, when it is not obvious>

## Out of scope

- <what a reader will assume is included, and is not — stated so the PR cannot claim it>
````

That is the whole body. A short paragraph above the story is acceptable only when the capability is
unfamiliar enough that the role and value are not self-explanatory — one or two sentences, not a
justification.

**Write criteria an implementer can turn into tests without asking a question.** "Supports steering"
is not a criterion. "A steer whose mode the adapter lacks returns `DeliveryStatus.Rejected` with a
capability error, and the adapter's queue log stays empty" is.

**Prefer the observable over "code exists".** The repository's own gate is the model: a build, a
status code, an event readable from `GET …/events`, an assertion that a negative control stays empty.

Write the body to a file and pass `--body-file`; a heredoc containing backticks and `$` is a shell
injection waiting to happen.

## Fields the issue view is the ticket

The issue view carries more than a title and a body. Every field below is visible on the ticket, so a
blank one is an unfinished job — set it at creation, not "later" ([GitHub issue fields](https://docs.github.com/en/issues/using-labels-and-milestones-to-track-work)).

| Field | How | Rule |
| --- | --- | --- |
| **Title** | `--title` | `<Area>: <observable outcome>`. The area is the owning project (`Control Plane`, `Gateway`, `Worker`, `Supervisor`, `Egress`, `Docs`) so `gh issue list` is readable. Outcome, not activity: "Worker: create the per-attempt namespace …" beats "Workspace work". |
| **Type** | `--type` | One of the repository's issue types (`Task`, `Bug`, `Feature` — [the repository's issue types](https://docs.github.com/en/issues/tracking-your-work-with-issues/configuring-issues/managing-issue-types-in-an-organization)). Use `Feature` for new capability, `Bug` for a defect with a reproduction, `Task` for a chore. Never leave it empty. |
| **Milestone** | `--milestone` | The roadmap milestone from [§21][21-roadmap] that this story completes ([milestones docs](https://docs.github.com/en/issues/using-labels-and-milestones-to-track-work)). A story that belongs to no milestone is not planned; either find its milestone or say why it is untracked in the report back. |
| **Labels** | `--label` | At least one label (`enhancement`, `bug`, `documentation`). `enhancement` is the default for a `Feature`. |
| **Project** | `--project` | Add to the board the team tracks ([Projects](https://docs.github.com/en/issues/planning-and-tracking-with-projects)). Requires the `project` scope — if `gh` refuses, say so rather than silently skipping the field. |
| **Priority** | `gh project item-edit --field Priority --value P1` | Set on the project item, because GitHub stores priority as a project field, not an issue field. If the board has no `Priority` field, say so and leave it for the board owner rather than inventing a label. Read the option names with `gh project field-list` before writing one — a value the field does not offer is rejected, and a field that does not exist is a silent no-op. |
| **Parent / sub-issue** | `--parent`, `--add-sub-issue` | Use when the work is a slice of a larger epic. Omit when it stands alone. |
| **Relationships** | `--blocked-by`, `--blocking` on create; `--add-blocked-by`, `--add-blocking` on edit | See [Blocking][blocking]. This replaces any prose "Blocked by" section. |

The flags differ by subcommand and neither accepts the other's form — `gh issue edit --blocked-by`
fails with `unknown flag: --blocked-by`, so a script that uses one everywhere stops on the first edge
it tries to add. `gh issue create` takes `--blocked-by` / `--blocking`, while `gh issue edit` takes
`--add-blocked-by` / `--add-blocking` (with `--remove-blocked-by` / `--remove-blocking` to undo).
Check with `gh issue edit --help` before scripting a pass that mixes both.

`gh issue create` sets type, milestone, label, and project directly with `--type`, `--milestone`,
`--label`, `--project`. `gh issue edit` uses the additive forms `--type`, `--milestone`, `--add-label`,
and `--add-project`, because `--project` there means something else. Priority and any other
single-select project field need `gh project item-edit --url <issue> --field Priority --value P1`.
Read the board's actual field names with `gh project field-list <number> --owner <org>` before writing
one — a wrong field name is a silent no-op.

Adding to a project needs the `project` scope (`gh auth refresh -s project`). When it is missing, `gh`
exits non-zero **after** the issue exists, so pass 1 must read the printed URL and keep the number
before it retries anything.

Delete the `/tmp/issue-*.md` files afterwards; the issue body is the artefact, not the file.

## Blocking

A blocking edge is the only ordering mechanism. There is no "Order" paragraph and no prose list of
what must come first — they duplicate the graph and go stale.

There is one edge to get right and one way to get it wrong, and confusing them is the most common
planning error.

| Relationship | Meaning | Use it when |
| --- | --- | --- |
| **Blocked by** (native dependency) | The blocked issue cannot be *finished* until the blocker is closed: the result would be wrong, or it cannot be tested | A genuine prerequisite — a type it consumes does not exist, an endpoint it calls is absent, a state it observes is unreachable |
| **Nothing** | The two issues can be written, reviewed, and merged in either order | A preference, a hint, or a shared refactor. Say it in the session report, not on the ticket |

A block is a claim about the *implementation*, not about attention. Ask: **if I finished the blocked
issue today, with the blocker still open, would the result be correct and testable?**

- If yes → it is not blocked. File it with no edge. The two tickets can be written, reviewed, and even
  merged in either order.
- If no → it is blocked, and the acceptance criterion that depends on the blocker says so. The sidebar
  shows the edge; the criterion shows why, because that is where an implementer will read it.

Signs you are over-blocking:

- The blocked issue could be proven with a double or a fake, with no blocker at all.
- The block exists because the two issues touch the same files.
- You blocked everything on the first issue because it is first.

A cycle is always a bug: if A blocks B and B blocks A, at least one is not a real dependency. GitHub
will accept the second edge and leave both stuck.

### The API

`gh issue create` takes `--blocked-by` / `--blocking`; `gh issue edit` takes `--add-blocked-by` /
`--add-blocking`. Both accept a number or a URL. Use those first; they are the whole job.

Behind them GitHub exposes issue dependencies as REST resources under the issue
([docs](https://docs.github.com/en/rest/issues/issue-dependencies)). The relationship is one
directional edge: **"issue X is blocked by issue Y"** is a row on X, and it reads as "Y blocks X" on
Y. There is no second edge to create — you only ever add `blocked_by` to the blocked issue.

Use the REST form for a batch or a script (`gh` 2.106 has no `gh issue dependency` subcommand):

| Operation | Request |
| --- | --- |
| List what blocks X | `GET /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by` |
| List what X blocks | `GET /repos/{owner}/{repo}/issues/{X}/dependencies/blocking` |
| Add "X is blocked by Y" | `POST /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by` with `{"issue_id": <Y's database id>}` |
| Remove that edge | `DELETE /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by/{Y's database id}` |

**The body takes the issue's database `id`, not its number, and not its `node_id`.** Three identifiers
exist and only one is accepted. `gh issue view 34 --json id` returns the GraphQL **node id**
(`I_kwDOWCC8as8AAAABlTIUnQ`) — not the integer — so read it with `gh api`:

```bash
gh api repos/<owner>/<repo>/issues/34 --jq .id    # -> 6798054557   (the integer)
gh api repos/<owner>/<repo>/issues/34 --jq .node_id  # -> I_kwDOWCC8as8AAAABlTIUnQ
```

The *number* is `34`, which is what a URL shows. Sending the number adds an edge to a different issue
in the same repository, silently; sending the node id fails validation.

**`gh api` stringifies `-f` values; `-F` infers the type.** Per `gh api --help`, `-f, --raw-field`
adds a string parameter and `-F, --field` adds a typed one. The endpoint validates `issue_id` as an
integer, so the raw form fails with:

```text
Invalid property /issue_id: `"6798054557"` is not of type `integer`.
```

Use `-F`. The failure text names the property, not the flag, which is why it reads as bad data
rather than bad syntax.

A full, verified sequence:

```bash
# 1. Resolve the database ids once.
blocker_id=$(gh api repos/<owner>/<repo>/issues/31 --jq .id)

# 2. Add the edge: issue 32 is blocked by issue 31.
gh api --method POST \
  repos/<owner>/<repo>/issues/32/dependencies/blocked_by \
  -F issue_id="$blocker_id" --jq '.number'
# -> 32            (201 Created, body is the blocked issue)

# 3. Read it back — do not trust the 201 alone.
gh api repos/<owner>/<repo>/issues/32/dependencies/blocked_by --jq '.[].number'
# -> 31
gh api repos/<owner>/<repo>/issues/32 --jq '.issue_dependencies_summary'
# -> {"blocked_by":1,"blocking":0,"total_blocked_by":1,"total_blocking":0}
#    (immediately after step 2; `blocking` counts grow as later issues are blocked on #32)
```

Removing a wrong edge. The `DELETE` is idempotent and returns `200` even when the edge does not
exist, so it is safe to re-run:

```bash
gh api --method DELETE \
  repos/<owner>/<repo>/issues/32/dependencies/blocked_by/"$(gh api repos/<owner>/<repo>/issues/31 --jq .id)"
```

Things the API will tell you, and what they mean:

| Response | Cause |
| --- | --- |
| `201` + issue body | Edge created |
| `422 "Target issue cannot be the same as the source issue"` | You sent the blocked issue's own id — usually because you passed a *number* that coincides with an id |
| `422 "… not of type integer"` | Used `-f` instead of `-F` |
| `404` | Wrong owner/repo, or the issue or its database id does not exist |
| `403` | The token lacks `issues: write` |

### Reading the whole graph

The per-issue summaries make an audit cheap. Run this after any batch of edits:

```bash
for n in 30 31 32 33 34; do
  printf "#%s blocked_by: " "$n"
  gh api "repos/<owner>/<repo>/issues/$n/dependencies/blocked_by" --jq '[.[].number] | join(",")'
done
```

Compare it against the graph you intended, edge by edge. A block you meant to add and did not is
invisible in every later view; a block you added by accident serializes work silently.

GitHub renders these as "Blocked by" in the issue sidebar and on the Projects board, so the plan is
legible without a prose dependency list that goes stale. A criterion that depends on the blocker says
why, in the acceptance list; the sidebar shows only the link.

## Worked example

Issue [#34](https://github.com/forge-fleet/forge-fleet/issues/34) — the Supervisor and its fake
runtime adapter — shows the shape. Its body is the story, then the criteria:

> **As a** platform engineer, **I want** a supervisor process whose runtime adapter contract is proven
> with a deterministic fake, **so that** capability refusal, command application, and
> `Starting → Running` are verified before a real engine can hide a bug in them.
>
> ```markdown
> ## Acceptance criteria
>
> - [ ] Claim → start the fake adapter → report running → `GET /v1/agent-runs/{id}` shows `Running`.
> - [ ] A steer in a mode the fake lacks returns `DeliveryStatus.Rejected` with a capability error,
>       the delivery ends `Failed`, and the adapter's queue log is empty (no `Enqueue` fallback).
> - [ ] `CommandApplied` is emitted only after a real `Applied` report, with `Source = Observed`.
> - [ ] `WorkerLoop` no longer reports a constant `applied: false`; its tests assert the hand-over.
> - [ ] A Supervisor that cannot reach the Control Plane fails closed at startup (LC-09).
>
> ## Out of scope
>
> - The Copilot SDK adapter and a real model call.
> - Job/Pod creation and checkpointing.
> - Mutual TLS on the Controller ↔ Supervisor channel.
> ```

The milestone and the `blocked by` edge carry the ordering; the body does not argue for it. #34 is
blocked by [#32](https://github.com/forge-fleet/forge-fleet/issues/32) because `Starting → Running` is
only worth reaching if the run can then leave `Running` — that fact appears as the *second* sentence of
the first criterion, where an implementer cannot miss it. It is **not** blocked by #31 or #33, because
the first version neither calls the Gateway nor runs in a Pod; a block on either would describe the
eventual path, not this story.

## Reporting back

A **plan** ends with the ranked draft and what you rejected; nothing was filed. A **filing** ends with
the issue numbers, one line each: the story's role and outcome, its milestone, and its blockers.

Keep the detail in the issues. For a filing, also say:

- which candidates were rejected and why — a plan that lists five items without saying what it left out
  cannot be reviewed;
- that each filed issue has its type, milestone, labels, and at least one edge or a stated "none";
- any field that could not be set, and the scope or permission that blocked it, rather than implying it
  succeeded.

<!--
  Reference-style definitions. VS Code's prompt-file validator resolves an inline
  link target as a file path and keeps the fragment, so a target with a #anchor is
  reported as a missing file. Anchored links in a skill or agent file are therefore
  written in reference style; they still render as links on GitHub. Do not inline them.
-->

[27-contract-status]: ../../../SPEC.md#27-contract-status
[blocking]: #blocking
[fields-the-issue-view-is-the-ticket]: #fields-the-issue-view-is-the-ticket
[sizing-before-you-write]: #sizing-before-you-write
[21-roadmap]: ../../../SPEC.md#21-roadmap
[211-lifecycle-implementation-order]: ../../../SPEC.md#211-lifecycle-implementation-order
[20-acceptance-criteria]: ../../../SPEC.md#20-acceptance-criteria
[9-roles-and-authorization]: ../../../SPEC.md#9-roles-and-authorization
[2-users]: ../../../SPEC.md#2-users
