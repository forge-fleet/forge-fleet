# Forge Fleet egress proxy image: Squid on Alpine, so the process is musl-linked.
#
# Why a local image instead of `ubuntu/squid`: the Debian build reserves ~595 GB of address space at startup and the
# kubelet cgroup charges it as memory, so it is OOM-killed on a kind node at any limit (measured, #76). The musl build
# stays bounded. Alpine's package is pinned by the base digest and by the version asserted below.
#
# Multi-arch: the base digest names the multi-arch index, so `--platform linux/amd64,linux/arm64` builds both.
#
#   docker buildx build --platform linux/amd64,linux/arm64 -t forgefleet/egress:local images/egress

# syntax=docker/dockerfile:1

ARG ALPINE_IMAGE=alpine@sha256:bc21487101ae47172509130ee1092cc273a831968d64b617776d1f69c81e42ab

FROM ${ALPINE_IMAGE}

# The version is asserted so a base bump that changes Squid is a build failure rather than a silent upgrade.
ARG SQUID_VERSION=6.12-r0
RUN apk add --no-cache "squid=${SQUID_VERSION}" \
    && test -x /usr/sbin/squid \
    && /usr/sbin/squid -v 2>&1 | grep -q "Version 6\." \
    && mkdir -p /var/tmp/squid /etc/squid/acl.d \
    && chown -R 13:13 /var/tmp/squid

USER 13:13

# The base config and the compiled ACLs are mounted by the chart; nothing policy-bearing is baked in.
ENTRYPOINT ["/usr/sbin/squid"]
CMD ["-N", "-f", "/etc/squid/base/squid.conf"]
