# Forge Fleet agent image: the shared base.
#
# Every agent image starts here: Pi at a pinned version, gh, git, a shell, Node (Pi's own runtime),
# the non-root user, and the entrypoint. A flavour — images/agent-pi-dotnet, images/agent-pi-java,
# or anything later — is `FROM` this image plus one language runtime, so the Pi pin, the gh
# checksums, and the entrypoint exist exactly once.
#
# Build order: this image must be built and tagged before a flavour, because a flavour names it.
# scripts/m0/verify-agent-image.sh does that, and .github/workflows/agent-images.yml does it in a
# first job. A flavour never copies from this file.
#
#   docker build --tag forgefleet/agent-pi-base:local images/agent-pi
#
# Multi-architecture by construction: TARGETARCH selects the runtime artifacts, so
# `docker buildx build --platform linux/amd64,linux/arm64` yields one image per architecture. Both
# architectures are supported or the build fails; see the `case` on GH checksums below.
#
# Pinned by digest: SEC-08 asks for pinned image digests so a tag re-point cannot change what runs.
# `scripts/m0/check-base-images.sh` reports whether a tag has moved since the pin.
#
# Nothing about a model provider is baked in — no key, no endpoint, no model id, no vendor name. The
# operator supplies the configuration at start, through a mounted directory or an environment key
# (SPEC §17 SEC-06, §15 LLM-01), so the same image runs against any OpenAI-compatible endpoint.
#
# The entrypoint and lib.sh are owned by root with mode 0755, so the agent can execute them but
# cannot rewrite them; a command the model runs cannot change how the next start behaves.

# syntax=docker/dockerfile:1

# Node 24 (linux/amd64 + linux/arm64 index), pinned by digest only. Docker resolves only the digest
# when a tag is also present, so a tag adds no safety and carrying both is reported as redundant; the
# comment states the release. Debian bookworm, which is what the flavours' runtimes must also target
# — a runtime built against a newer glibc links here and dies on first exec.
ARG NODE_IMAGE=node@sha256:115c0283a4266dd3efe6c0cd3841738842d8fd66fb8b4fd2eebbaee2ff7d27b8
# Exact version, never a range: issue #95 requires `pi --version` to equal the version named here,
# so a floating dependency cannot ship silently. Pi is MIT (@earendil-works/pi-coding-agent).
ARG PI_VERSION=1.8.0

# The Forge Fleet agent app is first-party and pinned to this source tree. One package carries two roles that run in
# different processes: the loopback bridge that is Pi's parent (ADR-0045) and the steering extension Pi loads with `-e`
# (ADR-0043). Its version is asserted beside Pi's, so a package copied without the matching manifest fails the build.
# Apache-2.0, the repository's own license; the licenses for agit and Steermate are recorded in ADR-0043.
ARG FORGE_FLEET_AGENT_VERSION=1.0.0

# The extension's directory in the image, derived from the package version so a pin drift is one value. Pi is given this
# path with `-e`, and the Supervisor's default `Steering:ExtensionPath` names it.
ARG FORGE_FLEET_AGENT_HOME=/opt/forge-fleet/agent

# gh CLI, pinned release with per-architecture checksums. The tarball is verified before it is
# unpacked; an unsupported TARGETARCH fails the build rather than installing a wrong binary.
ARG GH_VERSION=2.106.1
ARG GH_SHA256_AMD64=1bbab1a7006c882dcfb729ea48dd592958b0a681b38da26692018f941955266d
ARG GH_SHA256_ARM64=b661012cb007e5bb27ddc95946c1a4280d266f93af0c99cae7623b7480b72024

# Helm, pinned release with per-architecture checksums for the same reason as gh. An agent that
# edits charts/forgefleet must be able to run `helm lint` and `helm template` on its own work: both
# are offline, fast, and need no cluster, which is exactly the loop a chart change wants. The
# checksum is fetched over TLS from the vendor host and verified against this pin, so a re-pointed
# release fails the build rather than shipping.
ARG HELM_VERSION=4.3.3
ARG HELM_SHA256_AMD64=6cdf79e68da335e67f615c89c9ff090ff4733dbfef5ee8fd5f93ffbdd7460656
ARG HELM_SHA256_ARM64=4df87b2eb63600185b960efb3eb16524e4cc50a0165555943639fae4ca462637

# ---------------------------------------------------------------------------------------------
# Base: the toolchain every Pi image shares.
# ---------------------------------------------------------------------------------------------
FROM ${NODE_IMAGE} AS base

ARG TARGETARCH
ARG GH_VERSION
ARG GH_SHA256_AMD64
ARG GH_SHA256_ARM64
ARG HELM_VERSION
ARG HELM_SHA256_AMD64
ARG HELM_SHA256_ARM64
ARG PI_VERSION
ARG FORGE_FLEET_AGENT_VERSION
ARG FORGE_FLEET_AGENT_HOME

SHELL ["/bin/bash", "-o", "pipefail", "-c"]

# Before the install, not after: `npm install` checks for a newer npm as it runs, so an ENV declared
# further down the file is too late to suppress the notice it prints.
ENV NPM_CONFIG_UPDATE_NOTIFIER=false \
    NPM_CONFIG_FUND=false \
    NPM_CONFIG_AUDIT=false

# One layer for the whole toolchain. The pieces are sequential steps of the same lifecycle — apt
# installs, gh is fetched and checksummed, Pi is installed and its version asserted, then the
# non-root user is created — and splitting them would only add layers, since every input is an ARG
# that invalidates all of them together anyway.
#
# tini reaps the children a coding agent leaves behind and forwards signals, so `docker stop` ends
# the agent instead of orphaning its build processes.
#
# gh is a release tarball rather than apt's much older package, and its checksum is per
# architecture: this is the one place where "both architectures are equal targets" is asserted by
# the build itself (SPEC §3).
#
# python3 is here because an agent writes a program when a shell one-liner will not do, and the
# language it reaches for most often is Python. `node` is present as Pi's own runtime, so Python is
# the only common scripting runtime the base would otherwise lack. It is also the interpreter SPEC
# §20.1 AC-02 names when it tests that an agent's socket client cannot reach a forbidden domain —
# that test needs the interpreter to exist. python3-pip comes with it so a script's dependency can
# be installed rather than guessed. A Python *project* still gets its own flavour image, the way
# .NET and Java do; this is the scripting baseline, not a toolchain.
#
# --ignore-scripts: a package postinstall hook is remote code execution at build time with no
# review, and Pi ships its built bundle, so it has nothing to install. The version assertion is the
# acceptance criterion of issue #95 — it fails the build, not a later test run, if the pin drifts.
RUN set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends \
        bash \
        ca-certificates \
        curl \
        git \
        jq \
        less \
        openssh-client \
        python3 \
        python3-pip \
        ripgrep \
        tini \
        unzip; \
    rm -rf /var/lib/apt/lists/*; \
    case "${TARGETARCH}" in \
        amd64) gh_sha="${GH_SHA256_AMD64}"; helm_sha="${HELM_SHA256_AMD64}" ;; \
        arm64) gh_sha="${GH_SHA256_ARM64}"; helm_sha="${HELM_SHA256_ARM64}" ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image builds for amd64 and arm64 only" >&2; exit 1 ;; \
    esac; \
    gh_archive="gh_${GH_VERSION}_linux_${TARGETARCH}.tar.gz"; \
    curl -fsSL -o "/tmp/${gh_archive}" "https://github.com/cli/cli/releases/download/v${GH_VERSION}/${gh_archive}"; \
    echo "${gh_sha}  /tmp/${gh_archive}" | sha256sum -c -; \
    tar -xzf "/tmp/${gh_archive}" -C /tmp; \
    install -m 0755 "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}/bin/gh" /usr/local/bin/gh; \
    rm -rf /tmp/gh_*; \
    helm_archive="helm-v${HELM_VERSION}-linux-${TARGETARCH}.tar.gz"; \
    curl -fsSL -o "/tmp/${helm_archive}" "https://get.helm.sh/${helm_archive}"; \
    echo "${helm_sha}  /tmp/${helm_archive}" | sha256sum -c -; \
    tar -xzf "/tmp/${helm_archive}" -C /tmp; \
    install -m 0755 "/tmp/linux-${TARGETARCH}/helm" /usr/local/bin/helm; \
    rm -rf /tmp/helm-* /tmp/linux-${TARGETARCH}; \
    # The pin is asserted, like Pi's: a release that silently resolved to another version fails
    # here rather than at the first `helm lint` inside an agent. A prefix match, because helm
    # appends the VCS revision (`v4.3.3+gcd79a89`), which is the same release.
    installed_helm="$(helm version --short)"; \
    case "${installed_helm}" in \
        "v${HELM_VERSION}"|"v${HELM_VERSION}+"*) : ;; \
        *) \
            echo "helm version --short reported '${installed_helm}'" >&2; \
            echo "but the Dockerfile pins v${HELM_VERSION}" >&2; \
            exit 1 \
            ;; \
    esac; \
    npm install -g --ignore-scripts "@earendil-works/pi-coding-agent@${PI_VERSION}"; \
    installed="$(pi --version)"; \
    if [ "${installed}" != "${PI_VERSION}" ]; then \
        echo "pi --version reported '${installed}' but the Dockerfile pins '${PI_VERSION}'" >&2; \
        exit 1; \
    fi; \
    # `rm -rf`, not `npm cache clean --force`: the cache is a directory (89 MB here), removing it
    # needs no npm, and `clean --force` prints a warning about the flag it is being given.
    rm -rf /root/.npm /tmp/*; \
    \
    # Non-root by uid, not by name, so the image does not depend on a base-image user entry. \
    groupadd --gid 10001 agent; \
    useradd --uid 10001 --gid 10001 --create-home --shell /bin/bash agent; \
    mkdir -p /workspace; \
    chown -R 10001:10001 /workspace /home/agent

WORKDIR /workspace

ENV HOME=/home/agent \
    PI_OFFLINE=1 \
    PI_SKIP_VERSION_CHECK=1

# Owned by root, mode 0755: the agent executes the entrypoint but cannot rewrite it, so a command
# the model runs cannot make itself run again with a different credential path on the next start.
COPY --chmod=0755 entrypoint.sh /usr/local/bin/forge-fleet-entrypoint
COPY --chmod=0755 lib.sh /usr/local/bin/forge-fleet-lib.sh

# verify-runtime LAUNCHER EXPECTED_PREFIX: the one runtime check every flavour shares.
#
# It rejects a launcher whose shared libraries do not resolve — the failure that otherwise appears at
# run time when a runtime is copied from an image built against a newer glibc — and a version that
# does not begin with the expected prefix. Living in the base means a flavour cannot forget it.
#
# The body is a heredoc rather than an inline string because a nested `RUN bash -c '...'` would need
# three levels of quoting, which is a trap that silently produces a half-parsed script.
COPY --chmod=0755 <<'EOF' /usr/local/bin/verify-runtime
#!/usr/bin/env bash
set -euo pipefail
launcher="$1"
expected="$2"

if [ ! -x "$launcher" ]; then
    echo "runtime launcher $launcher is missing or not executable" >&2
    exit 1
fi

resolved="$(readlink -f "$launcher")"
if ldd "$resolved" 2>&1 | grep -q "not found"; then
    echo "runtime $launcher has unresolved libraries:" >&2
    ldd "$resolved" >&2
    exit 1
fi

actual="$("$launcher" --version 2>&1 | head -1)"
case "$actual" in
    "$expected"*) printf 'runtime ok: %s\n' "$actual" ;;
    *)
        echo "runtime $launcher reported '$actual', expected a value starting with '$expected'" >&2
        exit 1
        ;;
esac
EOF

# The agent app: the loopback bridge the Supervisor reaches, and the steering extension Pi imports with `-e`. One
# package, two process roles, so the loopback address, the environment allowlist, and the process-group reaper exist
# once. Root-owned and read-only to the agent: a command the model runs cannot replace the process that carries its own
# session, nor the code that handles its steering key. A missing or wrong dependency would surface as a bridge that
# cannot start, so the entry point is asserted here (ADR-0043, ADR-0045).
COPY --chmod=0755 agent ${FORGE_FLEET_AGENT_HOME}
RUN set -eu; \
    installed_agent="$(node -e "import('${FORGE_FLEET_AGENT_HOME}/package.json', { with: { type: 'json' } }).then((m) => console.log(m.default.version))")"; \
    if [ "${installed_agent}" != "${FORGE_FLEET_AGENT_VERSION}" ]; then \
        echo "the agent app reports '${installed_agent}' but the Dockerfile pins '${FORGE_FLEET_AGENT_VERSION}'" >&2; \
        exit 1; \
    fi; \
    node --check "${FORGE_FLEET_AGENT_HOME}/forge-fleet-agent.mjs"; \
    ln -s "${FORGE_FLEET_AGENT_HOME}/forge-fleet-agent.mjs" /usr/local/bin/forge-fleet-agent; \
    chmod -R a-w "${FORGE_FLEET_AGENT_HOME}"

USER 10001:10001

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/forge-fleet-entrypoint"]
CMD ["pi"]
