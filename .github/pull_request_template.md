Closes #

<!--
  Every section below is required unless it says otherwise. The reviewer traces each claim
  here to a test that would fail without the change, so a claim with no test is a finding.
  See the [pr-review skill](.github/skills/pr-review/SKILL.md) for how this body is reviewed.

  Keep each section to one to three sentences or a bullet list. Do not narrate the steps, restate
  the issue, or close with a summary. Evidence - the mapped test, the gate output, the rule cited -
  stays, however long.
-->

## What this makes true

<!--
  The observable end state, in two or three sentences. Name the thing that could not happen
  before: the state that was unreachable, the request that returned the wrong status, the
  transition nothing performed. Not a list of files.
-->

## Change

<!--
  Grouped by owning project (Contracts / Control Plane / Gateway / Worker / Supervisor /
  Egress / Docs). Say which rule the change implements: a SPEC requirement ID, an ADR, or an
  accepted decision in AGENTS.md. Cite it, do not restate it.
-->

## Acceptance criteria

<!--
  Copy the issue's criteria and say which test proves each one — a checklist, one line per
  criterion. "Covered by XTests" is a claim: the test must fail without the change. Delete a
  criterion only if the issue did not ask for it, and say so under Out of scope.
-->

- [ ] <criterion> — `<TestClass.TestName>`

## Gate

<!--
  Paste the commands you actually ran and what they printed. A green local run is what CI
  will reproduce; a red one is the first thing the reviewer reports.
-->

```text
dotnet build ForgeFleet.sln -warnaserror
dotnet test ForgeFleet.sln
dotnet format ForgeFleet.sln --verify-no-changes
./scripts/ci/check-analyzers.sh
```

## Out of scope — not claimed

<!--
  What a reader will assume this PR includes and it does not. State it, so [SPEC §27](SPEC.md#27-contract-status)
  stays honest and this description cannot be cited as proof of something the diff does not do.
-->

- <excluded work, and the issue or ADR it belongs to instead>

## Size

<!--
  Authored src/ files and new types. One line. Over about 15 files, say why this is one PR or list
  the slices; an invariant that must land atomically is a valid reason, "it was easier" is not.
-->

`src/` files: N · new types: M · projects: P

## Notes for review

<!--
  Decisions taken where the issue left a choice, deviations from the issue, and anything the
  tests deliberately do not exercise. Optional — delete the section if there is nothing.
-->
