# Forge Fleet Supervisor image.
#
# This image exists so the agent image can *install* the Supervisor instead of compiling it: the SDK and
# the whole build tree stay here, and the agent's Dockerfile copies a finished binary out of this image.
# Nothing about .NET reaches the agent images, whose job is to carry Pi, the language runtime, and the
# Supervisor, not a toolchain for building one of the platform's own processes.
#
# It is also a runnable image on its own, which is what makes the publish meaningful: a failure here is a
# failure of the Supervisor, not of whichever image happens to copy it.
#
# Multi-architecture by construction: the SDK runs on the build platform and publishes for TARGETARCH, so
# `docker buildx build --platform linux/amd64,linux/arm64` produces one binary per architecture without
# emulating the compiler.
#
#   docker buildx build --build-context repo=<repository root> -t forgefleet/supervisor:local images/supervisor
#
# The repository is a second, named context. The default context is this directory, so the SDK stage copies
# the projects it needs file by file and `artifacts/` never enters a layer.

# syntax=docker/dockerfile:1

# .NET SDK 11.0 (linux/amd64 + linux/arm64 index), pinned by digest only. Docker resolves only the digest when a
# tag is also present, so a tag adds no safety; the comment states the release. `scripts/m0/check-base-images.sh`
# reports whether the pin has moved.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:6a14ece77c00a311b43289dd63ba7ae5aec70242374648fb9c32e629a1434f7d
# .NET runtime dependencies 11.0. The publish is self-contained, so this is not a .NET runtime installation: it
# supplies the native prerequisites (OpenSSL, ca-certificates, tzdata) a self-contained binary expects.
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps@sha256:e774335391e7f308817411c09dc2066faf8de8250b1a2ee9cd6611024e366e71

FROM ${DOTNET_SDK_IMAGE} AS build

ARG TARGETARCH

# TARGETARCH is empty in a single-platform build, so the fallback is the SDK image's own architecture. The two
# name the same value differently: .NET calls the runtimes linux-x64 and linux-arm64, buildx calls the platforms
# amd64 and arm64. An unsupported value fails the build rather than producing a binary for the wrong platform.
RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64|arm64) : ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image builds for amd64 and arm64 only" >&2; exit 1 ;; \
    esac

WORKDIR /source

# Restore inputs first, so a source edit does not re-restore the package cache.
COPY --from=repo Directory.Build.props Directory.Packages.props global.json ./
COPY --from=repo src/ForgeFleet.Supervisor/ForgeFleet.Supervisor.csproj src/ForgeFleet.Supervisor/
COPY --from=repo src/ForgeFleet.ControlPlaneClients/ForgeFleet.ControlPlaneClients.csproj src/ForgeFleet.ControlPlaneClients/
COPY --from=repo src/ForgeFleet.Contracts/ForgeFleet.Contracts.csproj src/ForgeFleet.Contracts/

RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) runtime=linux-x64 ;; \
        arm64) runtime=linux-arm64 ;; \
    esac; \
    dotnet restore src/ForgeFleet.Supervisor/ForgeFleet.Supervisor.csproj -r "$runtime"

COPY --from=repo src/ src/

# Self-contained and single-file, so the image carries no .NET installation and the agent image has one artefact
# to copy. The build's own PDBs are dropped: nothing debugs them from the runtime image, and they would be the only
# thing in it that is not the binary the platform runs.
RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) runtime=linux-x64 ;; \
        arm64) runtime=linux-arm64 ;; \
    esac; \
    dotnet publish src/ForgeFleet.Supervisor/ForgeFleet.Supervisor.csproj \
        --configuration Release \
        --no-restore \
        -r "$runtime" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:DebugType=none \
        --output /app

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime

WORKDIR /opt/forge-fleet/supervisor

# Root-owned and 0755, so nothing that runs later can rewrite the binary. Non-root by uid, not by name, and the uid
# (10001) matches the agent image's, so the two containers share a workspace volume without an ownership mismatch.
#
# One layer for both steps: they are the same lifecycle — place the binary and drop privileges — and splitting them
# only adds a layer, since no instruction between them changes an input.
COPY --from=build /app/ForgeFleet.Supervisor /opt/forge-fleet/supervisor/ForgeFleet.Supervisor
COPY appsettings.json /opt/forge-fleet/supervisor/appsettings.json
RUN set -eu; \
    chmod 0755 /opt/forge-fleet/supervisor/ForgeFleet.Supervisor; \
    chmod 0644 /opt/forge-fleet/supervisor/appsettings.json; \
    test -x /opt/forge-fleet/supervisor/ForgeFleet.Supervisor; \
    groupadd --gid 10001 agent 2>/dev/null || groupmod --gid 10001 "$(getent group 10001 | cut -d: -f1)"; \
    useradd --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin agent 2>/dev/null \
        || usermod --uid 10001 --gid 10001 "$(getent passwd 10001 | cut -d: -f1)"; \
    true
USER 10001:10001

# The shipped configuration selects the Pi adapter, so the image can never silently run the fake. A host overrides any
# of it with Supervisor__* variables — the Control Plane URL, and TokenFile pointing at a mounted Secret — and nothing
# here names a provider or a credential.
#
# Steering stays disabled: the extension it drives lives inside Pi's own image, and how the two containers reach each
# other is the sidecar wiring #87 decides. A container that enabled it here would export a port and a key-file path for
# a session that has no key.
ENV DOTNET_CONTENTROOT=/opt/forge-fleet/supervisor \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

ENTRYPOINT ["/opt/forge-fleet/supervisor/ForgeFleet.Supervisor", "--contentRoot", "/opt/forge-fleet/supervisor"]
