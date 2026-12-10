# Forge Fleet Worker image.
#
# The Worker is the one trusted component that holds a cluster client: it registers with the Control Plane, claims a
# lease, provisions the per-attempt namespace from a fixed template, and deletes it after the run. It is published so an
# install can run it as a Deployment instead of a `dotnet run` on the cluster host, which is what the install acceptance
# criteria require (SPEC §6.1, §13; docs/architecture/infrastructure-management.md §10).
#
# Multi-architecture by construction: the SDK runs on the build platform and publishes for TARGETARCH, so
# `docker buildx build --platform linux/amd64,linux/arm64` produces one binary per architecture. The repository is a
# second, named context (`repo`), so `artifacts/` never enters a layer.
#
#   docker buildx build --build-context repo=<repository root> -t forgefleet/worker:local images/worker
#
# Base images are pinned by digest (SEC-08); `scripts/m0/check-base-images.sh` reports whether a pin has moved.

# syntax=docker/dockerfile:1

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet@sha256:ca396ece3f2a2e62c7a03f1d7d710b8bc7e8c9dea5597d091178d9f5bfca13f0

FROM ${DOTNET_SDK_IMAGE} AS build
ARG TARGETARCH
WORKDIR /source

# Restore inputs first, so a source edit does not re-restore the package cache.
COPY --from=repo Directory.Build.props Directory.Packages.props global.json ./
COPY --from=repo src/ForgeFleet.Worker/ForgeFleet.Worker.csproj src/ForgeFleet.Worker/
COPY --from=repo src/ForgeFleet.ControlPlaneClients/ForgeFleet.ControlPlaneClients.csproj src/ForgeFleet.ControlPlaneClients/
COPY --from=repo src/ForgeFleet.Contracts/ForgeFleet.Contracts.csproj src/ForgeFleet.Contracts/
RUN dotnet restore src/ForgeFleet.Worker/ForgeFleet.Worker.csproj -r linux-${TARGETARCH}

COPY --from=repo src/ src/
RUN dotnet publish src/ForgeFleet.Worker/ForgeFleet.Worker.csproj \
    --configuration Release \
    --no-restore \
    -r linux-${TARGETARCH} \
    --self-contained false \
    --output /app

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app

# Non-root by uid, not by name, so the image does not depend on a base-image user entry. The same uid the other images
# use, so a mounted Secret and a workspace volume have one owner to reason about.
RUN chown -R 10001:10001 /app
USER 10001:10001

COPY --from=build --chown=10001:10001 /app ./

# The Worker reads its in-cluster configuration from the mounted ServiceAccount and its bearer token from a projected
# Secret file, so it needs no credential in the image or in an environment variable (SPEC §17 SEC-06). The content root
# is /app, where the published appsettings.json lives.
ENV DOTNET_CONTENTROOT=/app \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

ENTRYPOINT ["dotnet", "/app/ForgeFleet.Worker.dll"]
