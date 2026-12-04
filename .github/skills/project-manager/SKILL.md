---
name: project-manager
description: Decide what this repository should build next, write the issues, and record which issue blocks which with GitHub's native issue dependencies. Use when asked to plan work, pick the next five issues, groom the backlog, or add a blocking relationship between issues.
metadata:
  short-description: Plan the backlog and record what blocks what
---

# Project manager

The job is to turn [SPEC.md](../../../SPEC.md) and the current code into a small, ordered set of
issues whose first line of defense is evidence. A plan that says "build the Worker" without naming
the file that does not exist is not a plan, it is a wish.

This skill covers three things and refuses a fourth:

1. **Decide** what is next, from the spec and the code.
2. **Write** each issue so an implementer can start without re-deriving the design.
3. **Order** the issues with GitHub's native dependencies, so a blocked ticket is visibly blocked.
4. It does not decide *what* to build — that is the SPEC's job. If the spec does not say it, the skill
   proposes a SPEC edit rather than inventing a requirement inside an issue.

## Hard rules

1. **Cite the code, not the noun.** Every claim that something is missing carries the command or the
   file that proves it. "`grep -rn \": IAgentRuntime\" src` returns nothing" is evidence; "the adapter
   is not done" is not.
2. **Do not over-claim status.** [§27](../../../SPEC.md#27-contract-status) is the single place that
   says what exists. An issue may make a `PoC` row true; it does not get to call a row `Implemented`
   because the issue was filed.
3. **Never fabricate a link.** Every relative link resolves from the file's own directory, every
   `SPEC.md#anchor` matches the generated heading anchor, and every `#N` issue reference points to an
   issue that exists.
4. **No dependency that is only a preference.** See [Blocking vs ordering](#blocking-vs-ordering). A
   wrong block serializes work that could have run in parallel and hides the real critical path.
5. **Re-verify a dependency after you add it.** The API returning `201` is not proof the graph is
   what you meant; list it back and read it.

## Reading the repository before writing anything

Reading is the expensive phase, so read in this order and stop when the design is clear
([AGENTS.md](../../../AGENTS.md) "Working rhythm").

| Source | What you take from it |
| --- | --- |
| [§21 Roadmap](../../../SPEC.md#21-roadmap) and [§21.1 order](../../../SPEC.md#211-lifecycle-implementation-order) | Which milestone is being worked on, and the intended sequence inside it |
| [§27 Contract status](../../../SPEC.md#27-contract-status) | What actually exists versus what is designed — the honest starting point |
| [§20 Acceptance criteria](../../../SPEC.md#20-acceptance-criteria) | Which AC/LC rows a piece of work would make provable |
| [ADR index](../../../docs/adr/README.md) | Decisions already taken; do not reopen one with a new issue |
| The code the change touches | Never plan against a file you have not opened |
| `gh issue list --state all` | What was already built, so you do not re-file a closed issue |

Then answer, in one sentence each, before writing a ticket:

- **What is impossible today because this is missing?** Name the component that cannot reach a state,
  or the transition that is unreachable.
- **What would prove it afterwards?** A test, a gate, a request that now returns a different answer.
  If nothing would prove it, the issue is too vague to file.
- **What is the smallest version that is still honest?** Cut the parts that need a cluster, a
  provider, or an adapter that does not exist, and say they are cut.

## Issue anatomy

The repository already has a shape that works; match it rather than inventing a template. Recent
examples: [#20](https://github.com/forge-fleet/forge-fleet/issues/20),
[#23](https://github.com/forge-fleet/forge-fleet/issues/23),
[#31](https://github.com/forge-fleet/forge-fleet/issues/31).

````markdown
## Why this is next

The gap, with evidence. Quote the state that is unreachable, the grep that returns nothing, the
§27 row that admits it. Link every file, ADR, and SPEC section the claim depends on.

## Scope

What the issue builds. Name the types, endpoints, and files, because "implement the Worker" is not
a scope. Put shared invariants in Contracts, I/O in the host project
([AGENTS.md](../../../AGENTS.md) "When adding a feature").

## Acceptance

Checks that would fail without the change and pass with it. Prefer the observable — an HTTP status,
a state transition, an event, a negative-control assertion — over "code exists".

## Out of scope — say so in the PR

The parts a reader will assume are included. Stating them keeps §27 honest and stops the PR
description from claiming more than the diff.
````

Write the body to a file and pass `--body-file`; a heredoc containing backticks and `$` is a shell
injection waiting to happen.

```bash
gh issue create --title "<area>: <observable outcome>" --body-file /tmp/issue.md --label enhancement
```

The title names the outcome, not the activity: "Worker: create the per-attempt namespace …" beats
"Workspace work". The prefix is the owning project (`Control Plane`, `Gateway`, `Worker`,
`Supervisor`, `Egress`), which is what makes `gh issue list` readable.

Delete the `/tmp/issue-*.md` files afterwards; the issue body is the artefact, not the file.

## Dependencies

### Blocking vs ordering

Only two relationships exist, and confusing them is the most common planning error.

| Relationship | Meaning | Use it when |
| --- | --- | --- |
| **Blocked by** (native dependency) | The blocked issue cannot be *finished* until the blocker is closed: the result would be wrong, or it cannot be tested | A genuine prerequisite — a type it consumes does not exist, an endpoint it calls is absent, a state it observes is unreachable |
| **Ordering / related** (prose in the body) | Read this first; shares context; would conflict in the same files | A preference, a hint, or a shared refactor |

A block is a claim about the *implementation*, not about attention. Ask: **if I finished the blocked
issue today, with the blocker still open, would the result be correct and testable?**

- If yes → it is not blocked. Write an "Order" note in prose and move on. The two tickets can be
  written, reviewed, and even merged in either order.
- If no → it is blocked, and the reason belongs in the issue body, not only in GitHub's sidebar.

Signs you are over-blocking:

- The blocked issue could be proven with a double or a fake, with no blocker at all.
- The block exists because the two issues touch the same files.
- You blocked everything on the first issue because it is first.

A cycle is always a bug: if A blocks B and B blocks A, at least one is not a real dependency. GitHub
will accept the second edge and leave both stuck.

### The API

GitHub exposes issue dependencies as REST resources under the issue
([docs](https://docs.github.com/en/rest/issues/issue-dependencies)). The relationship is one
directional edge: **"issue X is blocked by issue Y"** is a row on X, and it reads as "Y blocks X" on
Y. There is no second edge to create — you only ever add `blocked_by` to the blocked issue.

Three endpoints are all this skill needs:

| Operation | Request |
| --- | --- |
| List what blocks X | `GET /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by` |
| List what X blocks | `GET /repos/{owner}/{repo}/issues/{X}/dependencies/blocking` |
| Add "X is blocked by Y" | `POST /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by` with `{"issue_id": <Y's database id>}` |
| Remove that edge | `DELETE /repos/{owner}/{repo}/issues/{X}/dependencies/blocked_by/{Y's database id}` |

> `gh` 2.106 has no `gh issue dependency` subcommand. Use `gh api`.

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
legible without a prose dependency list that goes stale. Prose is still required for **why** — put the
reason in the issue body, because the sidebar shows only the link.

## Worked example

The five issues filed after M1's lease and delivery work, and the reasoning behind each edge:

| Issue | Relationship | Why the edge is real |
| --- | --- | --- |
| [#30](https://github.com/forge-fleet/forge-fleet/issues/30) Worker registration | blocked by nothing; blocks #33 | First: a worker must exist as a row before work can be attributed to it |
| [#31](https://github.com/forge-fleet/forge-fleet/issues/31) attempt credential | blocks #32 | The run cannot be terminated correctly until terminating also revokes the credential |
| [#32](https://github.com/forge-fleet/forge-fleet/issues/32) deadline reconciler | blocked by #31; blocks #33, #34 | Terminal states must be reachable before cleanup or the Supervisor can observe them |
| [#33](https://github.com/forge-fleet/forge-fleet/issues/33) workspace reconciler | blocked by #30, #32 | Acts only for a leased run under its own identity, and deletes on a terminal state |
| [#34](https://github.com/forge-fleet/forge-fleet/issues/34) fake runtime adapter | blocked by #32 | The `Starting → Running` report and the terminal path it lands on |

Note what is **not** blocked: #34 is not blocked by #31 or #33. The first version proves the adapter
contract with a fake and neither calls the Gateway nor runs in a Pod, so neither is a prerequisite to
finishing it. Blocking it on them would have described the *eventual* path rather than this issue's,
and would have hidden that #32 is the real critical path.

## Reporting back

Give the ordered set, one line each, with the evidence that made it next and its blockers. Keep the
detail in the issues. Say explicitly which candidates were rejected and why — a plan that lists five
items without saying what it left out cannot be reviewed.
