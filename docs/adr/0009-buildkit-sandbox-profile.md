# ADR-0009: BuildKit sandbox profile for untrusted project builds

|                  |                                                                                                                                                                                                                                                                                |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                           |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                     |
| **Spec**         | [§13.2 Build sequence](../../SPEC.md#132-build-sequence) · [§17 Security](../../SPEC.md#17-security-and-managed-egress) · [SEC-01](../../SPEC.md#17-security-and-managed-egress) · [SEC-07](../../SPEC.md#17-security-and-managed-egress) · [§21 M0](../../SPEC.md#21-roadmap) |
| **Related**      | [ADR index](README.md) · [ADR-0001](0001-dotnet-modular-monolith.md) · [ADR-0002](README.md) (sandbox runtime, pending) · [M0 evidence](../m0-poc.md) · [buildkitd.toml](../../images/buildkit-sandbox/buildkitd.toml)                                                         |
| **Verification** | [verify-buildkit-sandbox.sh](../../scripts/m0/verify-buildkit-sandbox.sh) · [Dockerfile.isolation](../../images/buildkit-sandbox/Dockerfile.isolation)                                                                                                                         |

## Context

[§13.2](../../SPEC.md#132-build-sequence) already fixes the shape of a build: a one-shot builder
runs `buildctl-daemonless.sh` with no `network.host` and no `security.insecure`. [SEC-07](../../SPEC.md#17-security-and-managed-egress)
adds what the builder must *not* share: a daemon, global secrets, or the host. The M0 gate is to
show those properties on untrusted input without relying on "the build succeeded".

Investigating the environment surfaced a default worth recording, because it is exactly the kind
of thing a successful build does not reveal:

> The Docker buildx `docker-container` driver starts buildkitd with
> `--allow-insecure-entitlement=network.host` by default. A client can then pass
> `--allow network.host` and get host networking, and nothing in a normal `docker build` output
> says so.

That is a per-build escalation path. [§13.2](../../SPEC.md#132-build-sequence) forbids it in
prose; this ADR records the configuration that removes it and the check that proves removal.

## Decision

**Untrusted builds run against a daemon that grants no insecure entitlement.** The daemon is
started without `--allow-insecure-entitlement` (and, for the containerized rootless daemon the
verification script uses, with `noProcessSandbox` so runc can mount inside it at all). With no
entitlement granted, `--allow security.insecure` and `--allow network.host` are both refused by
the daemon, not by the caller's discipline.

**The Controller forces network mode, and the Dockerfile cannot override it.** The build is driven
with `--opt force-network-mode=none`, which is the Dockerfile frontend's control for the whole
build. A hostile `RUN --network=host` then fails with `network.host is not allowed` rather than
being honoured. `--opt network=none` is *not* the right knob: it is accepted, does nothing, and the
build still reaches the network. That difference is asserted in the script, including a positive
control that shows the same build *does* reach the network without the flag.

**The daemon is the isolation boundary, not the Dockerfile.** A rootless daemon has no Docker
socket, no host bind mount, and its own filesystem namespace, so a build cannot reach them
regardless of what the project asks for. This is asserted two ways: by inspecting the daemon's own
`HostConfig`, and by having the build fail loudly if a socket, host path, credential directory,
credential variable, or daemon file is visible.

**Evidence is a failing assertion, not a green build.** [Dockerfile.isolation](../../images/buildkit-sandbox/Dockerfile.isolation)
exits non-zero if any property is violated and prints a positive sentinel only after every check
has run. The script treats "build succeeded" as insufficient: it requires the sentinel.

**The builder is separate from the agent.** The build does not run in an agent Pod and does not
receive the provider key, the GitHub App key, or registry credentials beyond its own push scope.
The PoC covers the network and filesystem isolation; scoped registry push belongs to the
Controller in M2.

## Consequences

- These checks require a Docker daemon that can run a privileged *daemon* container. The
  verification container itself is `moby/buildkit:rootless` run with `--security-opt
  seccomp=unconfined`, which is the documented way to run rootless BuildKit inside a container
  ([§13.2](../../SPEC.md#132-build-sequence) source note). On a host where that is unavailable the
  gate is **blocked**, not passed.
- `noProcessSandbox` is required only because the daemon runs inside a container in this setup. A
  native rootless daemon on the K3s host does not need it, and enabling it there would be a real
  weakening. It is scoped to the PoC config with a comment saying so.
- The PoC proves the properties for a single build on one architecture. It does not prove them for
  concurrent builds, for a build that pushes to a registry, or under a hostile CNI. Those remain
  [SEC-07](../../SPEC.md#17-security-and-managed-egress) work for M2/M3.
- Capability checks show `mknod` and `mount` are refused and no host block device is visible. They
  do not establish a kernel-level guarantee against every escape; [§4](../../SPEC.md#4-out-of-scope)
  is explicit that none is offered.
- The assertion image intentionally does **not** set `USER`. Those two checks only mean something
  as root: a non-root process is refused `mknod` by ordinary file permissions, so the assertion
  would pass even inside a privileged container. It runs as root and opens with a guard that fails
  the build if `id -u` is not 0, so adding `USER` later breaks the test loudly rather than quietly
  disarming it.
- Whether rootless BuildKit's security context works on **both** architectures is still open in
  [§25](../../SPEC.md#25-open-decisions-and-adr-backlog). The gate was run on the host's native
  architecture only; the multi-arch gate covers the *image*, not the builder.

## Verification

`./scripts/m0/verify-buildkit-sandbox.sh` — exits non-zero on any unmet expectation. It checks the
daemon's own configuration, runs the isolation assertions inside a build, proves the forced
network mode blocks egress and refuses a Dockerfile-level override, proves both insecure
entitlements are refused, and includes a positive control so a passing network check is meaningful.
