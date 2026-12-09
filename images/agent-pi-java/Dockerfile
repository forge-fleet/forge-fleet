# Forge Fleet agent image: Java.
#
# The shared base — Pi, gh, git, the shell, the entrypoint — plus a JDK. Nothing is copied from
# images/agent-pi/Dockerfile; this file starts from that image, so the Pi pin and the entrypoint
# exist in exactly one place.
#
# Build the base first, because this file names it:
#
#   docker build --tag forgefleet/agent-pi-base:local images/agent-pi
#   docker build --tag agent-pi-java images/agent-pi-java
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
# Temurin 25 JDK (linux/amd64 + linux/arm64 index), pinned by digest only. Docker resolves only the
# digest when a tag is also present, so carrying both adds no safety and is reported as redundant;
# the comment states the release. Ubuntu jammy is the closest Debian-family variant Temurin
# publishes, and its glibc is older than this base's, which is the safe direction for a copied
# runtime — an Alpine or newer-Debian JDK links here and then fails at run time.
ARG TEMURIN_JDK_IMAGE=eclipse-temurin@sha256:43d6f1775a0660b561c1c42edfdf8538a89672a040961acb3730c3ccc53c53de

FROM ${TEMURIN_JDK_IMAGE} AS java-sdk
FROM ${BASE_IMAGE}

USER root
COPY --from=java-sdk /opt/java/openjdk /opt/java/openjdk

# Maven and Gradle both want a cache under the agent's home. A missing or root-owned one turns the
# first build inside the agent into a permission failure, so they are created here and owned by the
# agent rather than left for the tool to create at run time.
#
# verify-runtime is the shared check the base installs: it rejects a launcher whose libraries do not
# resolve and a version that does not start with the expected prefix, so a JDK copied against the
# wrong glibc fails the build instead of the first run.
RUN set -eu; \
    ln -s /opt/java/openjdk/bin/java /usr/local/bin/java; \
    verify-runtime /usr/local/bin/java 'openjdk 25.'; \
    mkdir -p /home/agent/.m2 /home/agent/.gradle; \
    chown -R 10001:10001 /home/agent/.m2 /home/agent/.gradle
USER 10001:10001

ENV JAVA_HOME=/opt/java/openjdk \
    PATH=/opt/java/openjdk/bin:${PATH}
