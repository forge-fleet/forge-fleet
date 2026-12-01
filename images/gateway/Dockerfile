# Forge Fleet PoC image: the LLM Gateway.
#
# Multi-architecture by construction: BUILDPLATFORM runs the SDK, TARGETARCH selects the
# runtime image, so `docker buildx build --platform linux/amd64,linux/arm64` yields one image
# per architecture. No architecture-specific restore cache is shared between the two.
#
# Pinned by digest: SEC-08 asks for pinned image digests so a tag re-point cannot change what
# runs. The digest names the multi-arch index, so each TARGETARCH resolves to its own child
# manifest.
#
# Digest only, no tag: Docker resolves only the digest when both are present, so a tag adds no
# safety, and carrying both is reported as redundant. The cost is that a bare sha256 does not say
# which SDK version it is; the comment above each ARG states it, and
# `scripts/m0/check-base-images.sh` prints the current tag digest so a bump is a deliberate act
# rather than a guess.
#
# The image runs as a non-root user and contains no credential. The provider key is injected at
# runtime from the platform, never baked in (SPEC LLM-01, §17 SEC-06).

# .NET SDK 11.0 (linux/amd64 + linux/arm64 index)
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599
# ASP.NET Core runtime 11.0 (linux/amd64 + linux/arm64 index)
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet@sha256:ca396ece3f2a2e62c7a03f1d7d710b8bc7e8c9dea5597d091178d9f5bfca13f0

FROM ${DOTNET_SDK_IMAGE} AS build
ARG TARGETARCH
WORKDIR /source

# Restore inputs first so the layer cache survives source edits.
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ForgeFleet.LlmGateway/ForgeFleet.LlmGateway.csproj src/ForgeFleet.LlmGateway/
COPY src/ForgeFleet.Contracts/ForgeFleet.Contracts.csproj src/ForgeFleet.Contracts/
RUN dotnet restore src/ForgeFleet.LlmGateway/ForgeFleet.LlmGateway.csproj -r linux-${TARGETARCH}

COPY src/ src/
RUN dotnet publish src/ForgeFleet.LlmGateway/ForgeFleet.LlmGateway.csproj \
    --configuration Release \
    --no-restore \
    -r linux-${TARGETARCH} \
    --self-contained false \
    --output /app

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app

# Non-root by uid, not by name, so the image does not depend on a base-image user entry.
RUN chown -R 10001:10001 /app
USER 10001:10001

COPY --from=build --chown=10001:10001 /app ./

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true

EXPOSE 8080

# Liveness is the orchestrator's job: Kubernetes probes GET /healthz over HTTP (SPEC §16.8).
# A Docker HEALTHCHECK would need curl in the runtime image, which this image deliberately
# does not install.

ENTRYPOINT ["/app/ForgeFleet.LlmGateway"]
