# ADR-0036: The command list reads the command table; the delivery status comes from the latest delivery

|             |                                                                                                                                                                                                                                                                                                                                                                            |
| ----------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                             |
| **Date**    | 2026-12-06                                                                                                                                                                                                                                                                                                                                                                 |
| **Spec**    | [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation) · [§10 Data model](../../SPEC.md#10-data-model)                                                                                                                                                                                      |
| **Related** | [ADR-0022](0022-command-delivery-pull.md) delivery rows are written on first hand-over · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scoping · [ADR-0032](0032-run-list-cursor-paging.md) the sibling cursor list · [#56](https://github.com/forge-fleet/forge-fleet/issues/56) |
| **Verification** | [CommandListEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CommandListEndpointTests.cs)                                                                                                                                                                                                                                                                  |

## Context

[#56](https://github.com/forge-fleet/forge-fleet/issues/56) asks for the commands submitted against a run
with their current delivery status. The obvious source is `control_plane.command_deliveries`, but that table
has no row until a worker is first handed a command ([ADR-0022](0022-command-delivery-pull.md)): a list
reading only deliveries would omit every command that was accepted and not yet pulled, which is exactly the
state an operator most needs to see. The command table holds one row per accepted command and its status at
submit time, so the two sources have to be combined without letting one hide the other.

## Decision

### The list reads `commands` and derives the effective status in SQL

The query starts from `commands` for the run and joins the delivery at the command's highest
`LeaseEpoch` — the same "latest grant describes the command now" rule inspection already uses. When no
delivery row exists the effective status is the command row's, so a command that was accepted and not yet
pulled is `Accepted`, a command refused at submit reports `Rejected` (or `Failed` for a conflict), and the
same command is `Delivered` after a pull. The derivation, including the `status` filter, is expressed
inside the query rather than applied to a materialised page: filtering after the page bound would drop rows
from a page that was already limited, and the caller would read a short page as the whole set.

### The cursor is the run's command sequence

A command already has a dense, unique per-run `sequence` (the unique `(RunId, Sequence)` index), and the
worker's own pull cursor is the same value. The list orders by `sequence` ascending and resumes with
`sequence > after`, so a command submitted during paging always receives a larger sequence and sorts after
the cursor; it cannot shift, duplicate, or skip a row already returned. A negative cursor is a `400`, not
"start at the first command" ([§16.3](../../SPEC.md#163-steering-modes)).

### No new index

The query reads one run's commands, which the unique `(RunId, Sequence)` index already covers in the order
the page sorts on, then a single correlated lookup per returned command on the delivery's
`(CommandId, LeaseEpoch)` primary key. Neither is a scan, so no additional index is declared; adding one
for a read that already rides two existing keys would be cost without a measured need.

### The response is a summary, not the delivery row

`CommandSummaryResponse` carries identity, type, mode, actor, timestamps, the effective delivery status, and
the epoch that produced it — `leaseEpoch` is omitted until a delivery row exists, so its absence is what
says the command was only accepted. It omits the message, finalization actions, idempotency key, and the
delivery's attempt and result fields, following the run list's rule that a list returns what an operator
scans rather than the persisted row ([ADR-0032](0032-run-list-cursor-paging.md)).

## Consequences

- The read is project-scoped, so a run in another project is `404` like every other operator read
  ([ADR-0030](0030-project-binding-and-scoped-run-reads.md)); an unknown `status` is `400` rather than
  silently ignored.
- A caller cannot page toward newer commands; resuming always moves forward in sequence, and a surface that
  needs the newest state re-reads from the start.
- The list reports the latest delivery per command regardless of epoch, so a command delivered in an earlier
  epoch and then never redelivered still reports its last known status rather than reverting to `Accepted`.
- Inspection (`GET …/commands/{commandId}`) falls back to the command row's persisted status for the same
  reason, so a command refused at submit reads `Rejected` on both reads rather than `Rejected` from the list
  and `Accepted` from the inspection.
- `Applied` stays the adapter's confirmation; the list does not derive it from event names, which belongs to
  the run card.

## Verification

[CommandListEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CommandListEndpointTests.cs) asserts
one command is `Accepted` with no `leaseEpoch` before any pull and `Delivered` with the epoch after one, a
command refused at submit is `Rejected` from both the list and the inspection, pages by sequence across two
pages, filters by each effective status including alongside a `max` bound so a filtered page stays full,
asserts the summary omits the delivery and payload fields, and proves another project's run is `404`, an
unknown run is `404`, an unknown status is `400`, an anonymous caller is `401`, and a run with no commands is
an empty page.
