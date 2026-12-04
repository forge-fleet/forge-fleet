# ADR-0014: Bounded research gateway for untrusted external content

|             |                                                                                                                                                                                                                                                                   |
| ----------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Proposed (design only — nothing built)                                                                                                                                                                                                                            |
| **Date**    | 2026-12-01                                                                                                                                                                                                                                                        |
| **Spec**    | [§17 Security](../../SPEC.md#17-security-and-managed-egress) · [§18 Egress profiles](../../SPEC.md#18-egress-profiles-and-credentials) · [§8 Trust boundaries](../../SPEC.md#8-trust-boundaries) · [SEC-03, SEC-04](../../SPEC.md#17-security-and-managed-egress) |
| **Related** | [ADR index](README.md) · [Egress profiles §4.6, §6](../egress-profiles.md) · [Threat model T9](../security/threat-model.md) · [Infrastructure management](../architecture/infrastructure-management.md) · [ADR-0013 GitOps](0013-argocd-gitops.md)                |
| **Verification** | Nothing yet — Proposed; the acceptance list at the end of this record is the gate once built |

## Context

Coding agents genuinely need to read documentation and answers they were not shipped with. The
temptation is to add `stackoverflow.com` and friends to every developer profile. That is the wrong
trade, for a reason already recorded: [§1](../egress-profiles.md) states that *a permitted
destination is not necessarily a trusted content source*, and community sites are user-generated
content — the largest prompt-injection surface in the catalog.

The mechanism to grant it exists today: `research` is a profile, and multi-profile assignment is
supported (`egressProfiles: [dotnet-developer, research]`). What does not exist is anything that
makes research *bounded*. Three problems with granting the profile directly:

1. **Arbitrary outbound access.** The profile is four hostnames, but each hosts arbitrary content, so
   the agent may fetch anything those sites serve. [§17](../../SPEC.md#17-security-and-managed-egress)
   is explicit that a domain allowlist bounds reachability, not data loss.
2. **Untrusted content in a credentialed process.** The agent holds `GH_TOKEN`. A fetched page that
   instructs the model is a direct path from a stranger's text to a token with push rights
   ([T11, T12](../security/threat-model.md)).
3. **No bound on volume or direction.** A browser session is an exfiltration channel that looks like
   reading ([T9](../security/threat-model.md)).

[§6](../egress-profiles.md) already names the answer as a "controlled research gateway" and puts it
in roadmap phase 6. This ADR records the decision and its constraints, so it is not reinvented.

## Decision

**Research access is delivered by a gateway, not by an open profile, when a task needs it at all.**

The gateway is a trusted platform service that performs fetches on a workload's behalf and returns
text. An agent assigned `research` talks to the gateway; it does not get a proxy rule for the
research hosts.

**Shape, stated narrowly enough to review:**

- **Request, not browse.** The endpoint takes a query or an explicit URL and returns extracted text
  with provenance (`sourceUrl`, `fetchedAt`, `digest`). No raw HTML, no page scripts, no images — the
  prompt-injection surface is what survives extraction, not the whole page.
- **Bounded by construction.** A per-run fetch budget, a response size cap, an allowlist of origins,
  and a deadline. Exceeding any is a refusal, never a truncation reported as success.
- **Read-only, and unauthenticated to the origin.** The gateway holds no agent credential and sends
  none upstream. It cannot push, comment, or open a PR, so a successful injection gains no capability.
- **Attributed in the audit.** Every fetch records run, workload, origin, size, and digest, so
  "where did this answer come from" is answerable without storing the page.
- **Refuses rather than falls back.** No result, timeout, or policy denial returns an explicit error.
  It never silently widens to direct egress ([SPEC §16.3](../../SPEC.md#163-steering-modes)).

**Ownership follows ADR-0013 and §9.1.** The gateway deployment is chart-owned and GitOps-applied;
its origin allowlist is catalogue data in Git; per-run quotas are Control Plane state. An agent cannot
call the gateway to grant itself a fetch outside its budget.

**The `research` profile stays, with a changed meaning.** It becomes the marker that a workload may
use the gateway, not a set of destinations the proxy admits. The four hostnames leave the proxy
catalog.

## Consequences

Easier: a task can get research without a proxy exemption, and the injection path loses its payoff
because the fetching process holds no credentials and can only read.

Harder: there is now a service that fetches attacker-influenced content and parses it. Extraction is
a parser in a trusted component — that is a new attack surface and a dependency to keep patched. It
also needs its own budget accounting, because "fetch a page" costs something the LLM budget does not
model.

Unverified and deliberately not claimed: that extracted text is safe. Extraction removes markup, not
instructions. The control is the absence of authority, not the absence of hostility.

Not doing: TLS interception, a general-purpose web proxy for agents, or free-form browsing. A
"research browser" with its own separate profile and **no agent credentials** remains the escape
hatch for genuine browsing, as [§6](../egress-profiles.md) already describes.

## Verification

Nothing tests this yet; the decision is Proposed. When built, the checks are the acceptance
criteria the doc already defines — [EG-06, EG-14](../egress-profiles.md#13-acceptance-criteria) — plus:

- a fetch of an allowed origin returns text and a digest; a disallowed origin is refused;
- a run that exceeds its fetch budget is refused at the boundary, not degraded;
- the gateway's own credential store is empty of agent tokens, asserted by inspection;
- a page containing an instruction-shaped payload produces the same response as any other page —
  the gateway treats it as data, and nothing downstream executes it;
- with the gateway unavailable, a workload assigned `research` fails closed rather than direct.
