# Forge Fleet Control Plane image: the API and the console SPA in one image, on one origin.
#
# The console is a Vite build; its dist/ becomes wwwroot, so the browser loads the page and sends its
# bearer token to the same host. The API validates the token; the SPA derives no authorization. The
# static-host alternative was not chosen because two origins would need CORS and a second deployment
# for no gain in this milestone. ADR-0003.
#
# Multi-architecture by construction: BUILDPLATFORM runs both builds, TARGETARCH selects the runtime,
# so `docker buildx build --platform linux/amd64,linux/arm64` produces one image per architecture.
#
# Base images are pinned by digest (SEC-08). The Node digest names the multi-arch index for 24-alpine;
# the .NET digests name the same 11.0 indexes images/gateway uses.
#
# Build from the repository root:
#
#   docker build -f images/control-plane/Dockerfile -t forgefleet/control-plane:local .

# syntax=docker/dockerfile:1

ARG NODE_IMAGE=node@sha256:0b019592717d952c939500c73f855a8441f7b6d0b9ad4b4cdcaf086c7de477c4
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet@sha256:ca396ece3f2a2e62c7a03f1d7d710b8bc7e8c9dea5597d091178d9f5bfca13f0

FROM ${NODE_IMAGE} AS console
WORKDIR /console

# Locked install first, so a source edit does not re-download the toolchain.
COPY src/ForgeFleet.Console/package.json src/ForgeFleet.Console/package-lock.json ./
RUN npm ci

COPY src/ForgeFleet.Console/ ./
RUN npm run build

FROM ${DOTNET_SDK_IMAGE} AS build
ARG TARGETARCH
WORKDIR /source

# Restore inputs first, so the layer cache survives source edits.
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ForgeFleet.ControlPlane/ForgeFleet.ControlPlane.csproj src/ForgeFleet.ControlPlane/
COPY src/ForgeFleet.Contracts/ForgeFleet.Contracts.csproj src/ForgeFleet.Contracts/
COPY src/ForgeFleet.Integrations/ForgeFleet.Integrations.csproj src/ForgeFleet.Integrations/

RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) runtime=linux-x64 ;; \
        arm64) runtime=linux-arm64 ;; \
        *) echo "unsupported TARGETARCH '${TARGETARCH}': this image builds for amd64 and arm64 only" >&2; exit 1 ;; \
    esac; \
    dotnet restore src/ForgeFleet.ControlPlane/ForgeFleet.ControlPlane.csproj -r "$runtime"

COPY src/ForgeFleet.ControlPlane/ src/ForgeFleet.ControlPlane/
COPY src/ForgeFleet.Contracts/ src/ForgeFleet.Contracts/
COPY src/ForgeFleet.Integrations/ src/ForgeFleet.Integrations/
COPY src/Shared/ src/Shared/

RUN set -eu; \
    case "${TARGETARCH:-$(dpkg --print-architecture)}" in \
        amd64) runtime=linux-x64 ;; \
        arm64) runtime=linux-arm64 ;; \
    esac; \
    dotnet publish src/ForgeFleet.ControlPlane/ForgeFleet.ControlPlane.csproj \
        --configuration Release \
        --no-restore \
        -r "$runtime" \
        --self-contained false \
        --output /app

# The Web SDK publishes every appsettings*.json it finds. A local file is gitignored and excluded by
# .dockerignore, and this assertion keeps a change to either from baking an operator's password into
# the image. AGENTS.md rule 3, SPEC SEC-06.
RUN set -eu; \
    if find /app \( -name 'appsettings.local.json' -o -name 'appsettings.*.local.json' -o -name 'appsettings.*.Local.json' \) -print -quit | grep -q .; then \
        echo 'refusing to build: a local appsettings file reached the publish output' >&2; \
        exit 1; \
    fi

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app

# Non-root by uid, not by name, so the image does not depend on a base-image user entry.
COPY --from=build --chown=10001:10001 /app ./
COPY --from=console --chown=10001:10001 /console/dist ./wwwroot
USER 10001:10001

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true

EXPOSE 8080

# Liveness is the orchestrator's job: Kubernetes probes GET /healthz over HTTP (SPEC §16.8).
ENTRYPOINT ["/app/ForgeFleet.ControlPlane"]
