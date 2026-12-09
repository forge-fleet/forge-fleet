# Forge Fleet agent image: .NET.
#
# The shared base — Pi, gh, git, the shell, the entrypoint — plus the .NET SDK. Nothing is copied
# from images/agent-pi/Dockerfile; this file starts from that image, so the Pi pin and the entrypoint
# exist in exactly one place.
#
# Build the base first, because this file names it:
#
#   docker build --tag forgefleet/agent-pi-base:local images/agent-pi
#   docker build --tag agent-pi-dotnet images/agent-pi-dotnet
#
# --build-arg BASE_IMAGE=... names a different base, which is how CI passes a base it just built for
# one architecture instead of relying on a local tag.

# syntax=docker/dockerfile:1

# Every ARG a FROM line needs must be declared before the first FROM: an ARG inside a stage is not
# visible to a later FROM, and the build fails with "base name should not be blank".
# The default names a local build tag, never `latest`: a floating tag makes a rebuild silently pick
# up a different base, and a Dockerfile that resolves differently on two days is not reproducible.
# CI always passes an explicit digest through --build-arg.
ARG BASE_IMAGE=forgefleet/agent-pi-base:local
# .NET SDK 11.0 (linux/amd64 + linux/arm64 index), pinned to what the tag resolves to today.
# images/gateway carries an older digest for the same tag; that bump is its own change, and this file
# does not copy a stale pin just to look consistent.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d

FROM ${DOTNET_SDK_IMAGE} AS dotnet-sdk
FROM ${BASE_IMAGE}

USER root
COPY --from=dotnet-sdk /usr/share/dotnet /usr/share/dotnet

# ICU is a hard dependency of .NET's globalization; without it `dotnet` fails fast at startup. It is
# installed here rather than in the base so an image that does not need it does not carry it.
#
# verify-runtime is the shared check the base installs: it rejects a launcher whose libraries do not
# resolve and a version that does not start with the expected prefix, so an SDK copied against the
# wrong glibc fails the build instead of the first run.
#
# The `dotnet` command above runs as root with HOME=/home/agent, so the SDK creates
# /home/agent/.dotnet and /home/agent/.cache root-owned. The agent later runs as uid 10001, and the
# first `dotnet build` dies with "Access to the path '/home/agent/.dotnet/…sentinel' is denied".
# `dotnet --version` does not touch the sentinel, so it passes and hides the fault: the ownership is
# handed to the agent here, and verify-agent-image.sh builds a project to prove it.
RUN set -eu; \
    apt-get update; \
    apt-get install -y --no-install-recommends libicu-dev; \
    rm -rf /var/lib/apt/lists/*; \
    ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet; \
    verify-runtime /usr/local/bin/dotnet 11.; \
    mkdir -p /home/agent/.dotnet /home/agent/.cache; \
    chown -R 10001:10001 /home/agent/.dotnet /home/agent/.cache
USER 10001:10001

ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
