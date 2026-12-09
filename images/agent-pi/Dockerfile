# Forge Fleet agent image: Pi.
#
# One Dockerfile, two published tags, so the pins and the toolchain are written once:
#
#   docker build -t agent-pi        --target pi      images/agent-pi
#   docker build -t agent-pi-dotnet --target dotnet  images/agent-pi
#
# `pi` is the minimum an agent needs (Pi, git, gh, a shell). `dotnet` adds the .NET SDK on top of
# the same base — a separate stage, not a separate file, because a second copy of the Pi install
# and the gh checksums is exactly the drift this repository's DRY rule forbids.
#
# Multi-architecture by construction: TARGETARCH selects the runtime artifacts, so
# `docker buildx build --platform linux/amd64,linux/arm64` yields one image per architecture.
# Both architectures are supported or the build fails; see the `case` on GH checksums below.
#
# Pinned by digest: SEC-08 asks for pinned image digests so a tag re-point cannot change what
# runs. `scripts/m0/check-base-images.sh` reports whether a tag has moved since the pin.
#
# No credential is baked in. A provider key arrives as an environment variable at run time and is
# written by the entrypoint into a 0600 file under a 0700 directory, then removed from the
# process environment (SPEC §17 SEC-06, §15 LLM-01). `scripts/m0/verify-agent-image.sh` scans the
# built filesystem for key material and `auth.json`, and proves the scan can find something by
# planting a canary in a throwaway container first.

# syntax=docker/dockerfile:1

# Node 24 (linux/amd64 + linux/arm64 index), pinned by digest only. Docker resolves only the
# digest when a tag is also present, so a tag adds no safety and carrying both is reported as
# redundant; the comment states the release. Debian bookworm, which is also what the .NET 11
# images are built on — the dotnet stage copies the SDK into this base, so the libc must match.
ARG NODE_IMAGE=node@sha256:115c0283a4266dd3efe6c0cd3841738842d8fd66fb8b4fd2eebbaee2ff7d27b8
# .NET SDK 11.0 (linux/amd64 + linux/arm64 index), pinned to what the tag resolves to today.
# images/gateway carries an older digest for the same tag; that bump is its own change, and this
# file does not copy a stale pin just to look consistent.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d

# Exact version, never a range: issue #95 requires `pi --version` to equal the version named here,
# so a floating dependency cannot ship silently. Pi is MIT (@earendil-works/pi-coding-agent).
ARG PI_VERSION=1.8.0

# gh CLI, pinned release with per-architecture checksums. The tarball is verified before it is
# unpacked; an unsupported TARGETARCH fails the build rather than installing a wrong binary.
ARG GH_VERSION=2.106.1
ARG GH_SHA256_AMD64=1bbab1a7006c882dcfb729ea48dd592958b0a681b38da26692018f941955266d
ARG GH_SHA256_ARM64=b661012cb007e5bb27ddc95946c1a4280d266f93af0c99cae7623b7480b72024

# ---------------------------------------------------------------------------------------------
# Base: the toolchain every Pi image shares.
# ---------------------------------------------------------------------------------------------
FROM ${NODE_IMAGE} AS base

ARG TARGETARCH
ARG GH_VERSION
ARG GH_SHA256_AMD64
ARG GH_SHA256_ARM64
ARG PI_VERSION

SHELL ["/bin/bash", "-o", "pipefail", "-c"]

# One layer for the whole toolchain. The pieces are sequential steps of the same lifecycle — apt
# installs, then gh is fetched and checksummed, then Pi is installed and its version asserted — and
# splitting them would only add layers, since every input is an ARG that invalidates all of them
# together anyway.
#
# tini reaps the children a coding agent leaves behind and forwards signals, so `docker stop` ends
# the agent instead of orphaning its build processes.
#
# gh is a release tarball rather than apt's much older package, and its checksum is per
# architecture: this is the one place where "both architectures are equal targets" is asserted by
# the build itself (SPEC §3).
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
        ripgrep \
        tini \
        unzip; \
    rm -rf /var/lib/apt/lists/*; \
    case "${TARGETARCH}" in \
        amd64) gh_sha="${GH_SHA256_AMD64}" ;; \
        arm64) gh_sha="${GH_SHA256_ARM64}" ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image builds for amd64 and arm64 only" >&2; exit 1 ;; \
    esac; \
    gh_archive="gh_${GH_VERSION}_linux_${TARGETARCH}.tar.gz"; \
    curl -fsSL -o "/tmp/${gh_archive}" "https://github.com/cli/cli/releases/download/v${GH_VERSION}/${gh_archive}"; \
    echo "${gh_sha}  /tmp/${gh_archive}" | sha256sum -c -; \
    tar -xzf "/tmp/${gh_archive}" -C /tmp; \
    install -m 0755 "/tmp/gh_${GH_VERSION}_linux_${TARGETARCH}/bin/gh" /usr/local/bin/gh; \
    rm -rf /tmp/gh_*; \
    npm install -g --ignore-scripts "@earendil-works/pi-coding-agent@${PI_VERSION}"; \
    installed="$(pi --version)"; \
    if [ "${installed}" != "${PI_VERSION}" ]; then \
        echo "pi --version reported '${installed}' but the Dockerfile pins '${PI_VERSION}'" >&2; \
        exit 1; \
    fi; \
    npm cache clean --force; \
    rm -rf /root/.npm /tmp/*

# Non-root by uid, not by name, so the image does not depend on a base-image user entry.
RUN groupadd --gid 10001 agent; \
    useradd --uid 10001 --gid 10001 --create-home --shell /bin/bash agent; \
    mkdir -p /workspace; \
    chown -R 10001:10001 /workspace /home/agent

WORKDIR /workspace

ENV HOME=/home/agent \
    PI_OFFLINE=1 \
    PI_SKIP_VERSION_CHECK=1 \
    NPM_CONFIG_UPDATE_NOTIFIER=false

# Owned by root, mode 0755: the agent executes the entrypoint but cannot rewrite it, so a command
# the model runs cannot make itself run again with a different credential path on the next start.
COPY --chmod=0755 entrypoint.sh /usr/local/bin/forge-fleet-entrypoint
COPY --chmod=0755 lib.sh /usr/local/bin/forge-fleet-lib.sh

USER 10001:10001

ENTRYPOINT ["/usr/bin/tini", "--", "/usr/local/bin/forge-fleet-entrypoint"]
CMD ["pi"]

# ---------------------------------------------------------------------------------------------
# dotnet: the same base plus the .NET SDK. `--target dotnet` publishes tag `agent-pi-dotnet`.
# ---------------------------------------------------------------------------------------------
FROM ${DOTNET_SDK_IMAGE} AS dotnet-sdk

FROM base AS dotnet

USER root
COPY --from=dotnet-sdk /usr/share/dotnet /usr/share/dotnet
# ICU is a hard dependency of .NET's globalization: without it `dotnet` fails fast at startup. It
# is installed here rather than in `base` so the image that does not need it does not carry it.
RUN set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends libicu-dev; \
    rm -rf /var/lib/apt/lists/*; \
    ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet
USER 10001:10001

ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# ---------------------------------------------------------------------------------------------
# pi: the default (last) stage, so a plain `docker build` produces the small image.
# ---------------------------------------------------------------------------------------------
FROM base AS pi
