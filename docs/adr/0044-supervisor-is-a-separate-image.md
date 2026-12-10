# ADR-0044: The Supervisor is its own image, run beside the agent

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                                                        |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                            |
| **Spec**         | [§16.7 Agent Supervisor](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§6.2 What talks to what](../../SPEC.md#62-what-talks-to-what) · [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) · [§18.1 GitHub token lifecycle](../../SPEC.md#181-github-token-lifecycle) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                  |
| **Related**      | [ADR-0029](0029-supervisor-fake-runtime-adapter.md) the Supervisor and its start report · [ADR-0041](0041-pi-rpc-runtime-adapter.md) the Pi RPC adapter · [ADR-0043](0043-pi-immediate-steering-extension-channel.md) the steering channel · [issue #87](https://github.com/forge-fleet/forge-fleet/issues/87) lease owner in the Pod · [issue #95](https://github.com/forge-fleet/forge-fleet/issues/95) the agent image |
| **Verification** | [verify-supervisor-image.sh](../../scripts/m0/verify-supervisor-image.sh) · [SupervisorControlPlaneOptionsTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorControlPlaneOptionsTests.cs) · [verify-multiarch.sh](../../scripts/m0/verify-multiarch.sh) · [agent-images.yml](../../.github/workflows/agent-images.yml)                                                                                                     |

## Context

[SPEC §16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) originally said the Supervisor is "a small
process inside the agent image". Issue [#95](https://github.com/forge-fleet/forge-fleet/issues/95) asks for the Pi
agent image, and its first draft therefore compiled the Supervisor into that image: a .NET SDK stage in the
Dockerfile and a published binary copied into the Pi layer.

Two problems made that shape wrong for the product, not merely for the build:

1. **The agent and the Supervisor would share a uid and a PID namespace.** The Supervisor authenticates to the
   Control Plane with a bearer token. A process's environment is readable by its own uid through
   `/proc/<pid>/environ` on Linux, so a command the model runs in the same container could read the token from the
   Supervisor's environment and impersonate it. [PiProcessTransport](../../src/ForgeFleet.Supervisor/PiProcessTransport.cs)
   (then `PiProcessFactory`) already gives the *child* Pi an allowlisted environment; that defends the child, not the sibling.
   [SPEC §6.2](../../SPEC.md#62-what-talks-to-what) says "nothing in `ws-per-attempt` talks to the cloud host
   directly", and a same-container Supervisor is the largest version of that exception.
2. **A .NET SDK in every agent image is a toolchain nobody asked for.** The agent image exists to carry Pi, a
   language runtime, and repository tooling; an SDK to compile one of the platform's own processes belongs to that
   process's image.

The Supervisor's transport constrains the alternatives. [ADR-0041](0041-pi-rpc-runtime-adapter.md) has it spawn Pi as
a child and speak JSONL over the child's stdin and stdout. A separate container has a separate PID namespace, so it
cannot hold those pipes; a sidecar that owns Pi's process needs the RPC protocol over a socket instead.

## Decision

### The Supervisor ships as its own image, and no agent image contains it

[`images/supervisor`](../../images/supervisor/Dockerfile) compiles the Supervisor once, as a self-contained
single-file binary, on a digest-pinned `runtime-deps` base. The repository is a named `repo` build context, so the
SDK stage copies the projects it needs and `artifacts/` never enters a layer. It is published independently
(`ghcr.io/<owner>/<repo>/supervisor`), and a change to it does not rebuild an agent image — the same independence the
flavours have from each other.

The two images therefore stand apart: an agent image carries Pi, `gh`, `git`, the shell and the language runtime;
the Supervisor image carries the host that claims the lease, starts the adapter, and reports. The dependency that
matters is at run time, in the Pod, not in a Dockerfile.

### The intended deployment is a sidecar, and the Pod wiring is #87's decision

Running the two as containers in the same Pod gives the Supervisor its own PID namespace and its own environment: the
agent process cannot read the Supervisor's token, and the Supervisor can observe the agent's exit. That is the reason
this ADR separates them. The precise Pod manifest — which container claims the lease, how the shared workspace PVC is
mounted, and whether the agent reaches the Control Plane at all — is [issue #87](https://github.com/forge-fleet/forge-fleet/issues/87),
and this ADR does not pre-empt it.

### The Control Plane bearer token is read from a file, never a sidecar's environment

`Supervisor:ControlPlane:TokenFile` names a file whose contents are the bearer token; it is read once at startup and
preferred over `Token`. A Kubernetes Secret projected as a file is not in `/proc/<pid>/environ`, cannot be inherited
by a child, and does not appear in `docker inspect`. `Token` remains for development and for a caller that has no
volume to mount; a path that does not exist throws at startup rather than starting without a credential
([SPEC §19 LC-09](../../SPEC.md#202-lifecycle-lc)).

## Consequences

- [SPEC §16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) and the component table change from "inside
  the agent image" to "its own image, run as a sidecar". This ADR records the *how*; the SPEC edit is the authority.
- [ADR-0041](0041-pi-rpc-runtime-adapter.md) is not superseded: the adapter still spawns Pi as a child and speaks
  JSONL. A sidecar that owns Pi's process would need a socket transport, which is a separate change.
- The agent images lose nothing they had: no Supervisor, no SDK, no build tree. `scripts/m0/verify-agent-image.sh`
  keeps its existing checks, and `scripts/m0/verify-supervisor-image.sh` asserts the Supervisor image's own claims.
- The Supervisor image is runnable on its own — it refuses to start with no Control Plane configured — so a failure
  is attributable to it rather than to whichever image happens to embed it.
- [§27](../../SPEC.md#27-contract-status) records that the images exist and are gated, and that the sidecar wiring is
  still open.

## Verification

`./scripts/m0/verify-supervisor-image.sh`, and `dotnet test ForgeFleet.sln`, with these failing without the change:

- The Supervisor image runs as uid 10001, contains no key material or `auth.json`, and the same scan finds a planted
  canary, so a clean result means something.
- No agent image contains the Supervisor or a .NET SDK: the agent image's Dockerfile does not reference
  `images/supervisor`, and `verify-agent-image.sh` asserts the rest of that image's contract unchanged.
- `docker run` with no `Supervisor__*` configuration exits non-zero, so the image fails closed
  ([SPEC §19 LC-09](../../SPEC.md#202-lifecycle-lc)).
- The shipped `appsettings.json` selects the Pi adapter and the host logs that directory as its content root, so a
  container cannot silently run the fake.
- A token mounted as a file gets the host past the "Token is required" startup check, and its value appears in no log
  line; `SupervisorControlPlaneTokenFileTests` covers the read, the trim, and the precedence over `Token`.
- `./scripts/m0/verify-multiarch.sh --supervisor` builds the image for `linux/amd64` and `linux/arm64` and asserts both
  in the produced OCI index.
