#!/usr/bin/env bash
# Verify the LLM Gateway chart (SPEC §6.2, §17 SEC-03; docs/architecture/
# infrastructure-management.md §9.1).
#
# The chart owns both halves of the Gateway's policy. Ingress has one job: admit attempt namespaces
# and nothing else. Egress has one job: cluster DNS plus the provider the operator names, which
# SPEC §6.2 records as the one route out of the cluster that does not pass the egress proxy. This
# script renders the chart and asserts each property that job depends on, then breaks each property
# in turn and requires the assertion to reject it. The negative controls are the point: a test that
# only proves "the Gateway is reachable" would pass a policy that admits the whole cluster.
#
# Requires: helm, ruby (stdlib YAML/JSON), python3 (stdlib), bash. No cluster, no credential.
#
# What this does NOT prove: that a real attempt reaches the Gateway through a real cluster's
# NetworkPolicy, that the Gateway image enforces budgets, or that the operator named the right
# provider addresses. Those need a cluster, the Gateway deployment, and a provider.
#
#   ./scripts/gateway/verify-gateway-chart.sh

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo_root/charts/forgefleet-gateway"
release="gateway-check"
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

pass() { printf '  PASS  %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1"; failures=$((failures + 1)); }
failures=0

yaml_to_json() {
  ruby -ryaml -rjson -e 'puts JSON.generate(YAML.load_stream($stdin.read).compact)'
}

render() {
  local dir="$1"
  shift
  mkdir -p "$dir"
  helm template "$release" "$chart" "$@" > "$dir/manifest.yaml"
  yaml_to_json < "$dir/manifest.yaml" > "$dir/manifest.json"
}

# assert <description> <python snippet> [manifest.json]
assert() {
  local description="$1" snippet="$2" json="${3:-$workdir/base/manifest.json}"
  if python3 - "$json" <<<"$snippet" >/dev/null 2>&1; then
    pass "$description"
  else
    fail "$description"
  fi
}

echo "== 1. helm lint and helm template"
if helm lint "$chart" > "$workdir/lint.txt" 2>&1; then
  pass "helm lint"
else
  fail "helm lint failed"
  sed 's/^/        /' "$workdir/lint.txt"
fi

if render "$workdir/base"; then
  pass "helm template renders from the default values"
else
  fail "helm template failed"
  exit 1
fi

# The assertion shared by the positive test and every negative control. Keeping one copy means a
# control cannot pass because it was checked against a weaker rule than the real policy.
# Policies are selected by name, never by document position: the chart renders one document per
# policy, and a check that silently read the wrong one would assert the wrong thing.
gateway_policy_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert {d["kind"] for d in docs} == {"NetworkPolicy"}, sorted({d["kind"] for d in docs})

# The exact set, not just the policy we selected. A check that found the ingress document and
# stopped would pass a second, permissive policy rendered beside it.
names = {d["metadata"]["name"] for d in docs}
assert names == {
    "gateway-check-forgefleet-gateway-ingress",
    "gateway-check-forgefleet-gateway-egress-dns",
}, names

ingress = [d for d in docs if d["metadata"]["name"].endswith("-ingress")]
assert len(ingress) == 1, [d["metadata"]["name"] for d in docs]
p = ingress[0]
assert p["metadata"]["namespace"] == "platform", p["metadata"]["namespace"]

# Ingress only. The egress half is a separate policy document, so one widened policy can never
# change both directions without this check noticing.
assert p["spec"]["policyTypes"] == ["Ingress"], p["spec"]["policyTypes"]

# The pod selector names the Gateway, not the namespace. An empty or absent selector would apply
# the rule to every pod in the Gateway namespace.
pod_labels = p["spec"]["podSelector"]["matchLabels"]
assert pod_labels == {"app.kubernetes.io/name": "forgefleet-gateway"}, pod_labels

# Exactly one source and no second rule. The only source is a namespaceSelector whose matchLabels
# are exactly the attempt labels; no podSelector, no ipBlock, and no empty selector.
rules = p["spec"]["ingress"]
assert len(rules) == 1, rules
sources = rules[0]["from"]
assert len(sources) == 1, sources
src = sources[0]
assert set(src) == {"namespaceSelector"}, src
assert "podSelector" not in src and "ipBlock" not in src, src
ns = src["namespaceSelector"]
assert set(ns) == {"matchLabels"}, ns
labels = ns["matchLabels"]
assert labels == {
    "app.kubernetes.io/name": "forgefleet-workspace",
    "app.kubernetes.io/managed-by": "forgefleet",
}, labels
assert labels, "empty selector would admit every namespace"

# One TCP port, the configured one. DNS and proxy ports do not belong here: the Gateway's clients
# are attempts, and its own outbound path is a separate policy document.
ports = rules[0]["ports"]
assert len(ports) == 1, ports
assert ports[0] == {"protocol": "TCP", "port": 8080}, ports[0]
INNER
)

# The egress half. Asserted separately so a control can break one direction without the other, and
# so the default render is held to "no provider rule": an install that has not said where its
# provider is must not reach one.
gateway_egress_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert {d["kind"] for d in docs} == {"NetworkPolicy"}, sorted({d["kind"] for d in docs})
policies = docs

# The default render is exactly the ingress and DNS policies. An extra policy — a future
# -monitoring allow, for example — would widen the Gateway's network without changing either
# document this check selected.
names = {d["metadata"]["name"] for d in policies}
assert names == {
    "gateway-check-forgefleet-gateway-ingress",
    "gateway-check-forgefleet-gateway-egress-dns",
}, names

assert not [d for d in policies if d["metadata"]["name"].endswith("-egress-provider")], \
    "the default values must render no provider rule"

dns = [d for d in policies if d["metadata"]["name"].endswith("-egress-dns")]
assert len(dns) == 1, [d["metadata"]["name"] for d in policies]
d = dns[0]
assert d["metadata"]["namespace"] == "platform", d["metadata"]["namespace"]

# The pod selector names the Gateway, exactly as the ingress policy does. An empty selector would
# give every pod in the namespace a DNS path.
assert d["spec"]["podSelector"]["matchLabels"] == {"app.kubernetes.io/name": "forgefleet-gateway"}, \
    d["spec"]["podSelector"]

# Egress only, one rule, one peer: cluster DNS. The Gateway resolves its provider through the
# cluster resolver, and nothing else is reachable without an operator-stated destination.
assert d["spec"]["policyTypes"] == ["Egress"], d["spec"]["policyTypes"]
rules = d["spec"]["egress"]
assert len(rules) == 1, rules
peers = rules[0]["to"]
assert len(peers) == 1, peers
peer = peers[0]
assert set(peer) == {"namespaceSelector"}, peer
assert peer["namespaceSelector"]["matchLabels"] == {"kubernetes.io/metadata.name": "kube-system"}, peer
assert rules[0]["ports"] == [{"protocol": "UDP", "port": 53}, {"protocol": "TCP", "port": 53}], rules[0]["ports"]
INNER
)

# The provider rule, rendered from operator values. Both branches (with and without `except`) are
# asserted because `except` is the one field that can silently narrow or widen the destination.
gateway_provider_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
names = {d["metadata"]["name"] for d in docs}
assert names == {
    "gateway-check-forgefleet-gateway-ingress",
    "gateway-check-forgefleet-gateway-egress-dns",
    "gateway-check-forgefleet-gateway-egress-provider",
}, names

provider = [d for d in docs if d["metadata"]["name"].endswith("-egress-provider")]
assert len(provider) == 1, [d["metadata"]["name"] for d in docs]
d = provider[0]
assert d["metadata"]["namespace"] == "platform", d["metadata"]["namespace"]
assert d["spec"]["podSelector"]["matchLabels"] == {"app.kubernetes.io/name": "forgefleet-gateway"}, \
    d["spec"]["podSelector"]
assert d["spec"]["policyTypes"] == ["Egress"], d["spec"]["policyTypes"]

# One rule per destination in one policy: a policy per destination would share a name and the last
# one rendered would silently replace the others.
rules = d["spec"]["egress"]
assert len(rules) == 3, rules
for rule in rules:
    peers = rule["to"]
    assert len(peers) == 1, peers
    peer = peers[0]
    assert set(peer) == {"ipBlock"}, peer
    block = peer["ipBlock"]
    assert set(block) <= {"cidr", "except"}, block
    if block["cidr"] == "203.0.113.0/24":
        assert block.get("except") == ["198.51.100.0/24"], block
        assert rule["ports"] == [{"protocol": "TCP", "port": 443}], rule["ports"]
    elif block["cidr"] == "198.18.0.0/15":
        assert "except" not in block, block
        assert rule["ports"] == [{"protocol": "TCP", "port": 8443}], rule["ports"]
    elif block["cidr"] == "2001:db8::/32":
        assert block.get("except") == ["2001:db8:1::/48"], block
        assert rule["ports"] == [{"protocol": "TCP", "port": 9443}], rule["ports"]
    else:
        raise AssertionError(block)
INNER
)

# The IPv4-embedded form has its own render, so it also has its own exact-policy check. The default,
# provider, and configured checks select different manifests; a policy rendered only when a CIDR
# contains `ffff` would otherwise be invisible to every one of them.
gateway_ipv6_embedded_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
names = {d["metadata"]["name"] for d in docs}
assert names == {
    "gateway-check-forgefleet-gateway-ingress",
    "gateway-check-forgefleet-gateway-egress-dns",
    "gateway-check-forgefleet-gateway-egress-provider",
}, names

provider = [d for d in docs if d["metadata"]["name"].endswith("-egress-provider")]
assert len(provider) == 1, [d["metadata"]["name"] for d in docs]
d = provider[0]
assert d["metadata"]["namespace"] == "platform", d["metadata"]["namespace"]
assert d["spec"]["podSelector"]["matchLabels"] == {"app.kubernetes.io/name": "forgefleet-gateway"}, \
    d["spec"]["podSelector"]
assert d["spec"]["policyTypes"] == ["Egress"], d["spec"]["policyTypes"]

expected = [
    "::FFFF:192.0.2.1/128",
    "0:0:0:0:0:ffff:192.0.2.1/128",
    "::ffff:0:0:192.0.2.1/128",
    "1::ffff:192.0.2.1/128",
]
rules = d["spec"]["egress"]
assert len(rules) == len(expected), rules
for rule, cidr in zip(rules, expected):
    peers = rule["to"]
    assert len(peers) == 1, peers
    peer = peers[0]
    assert set(peer) == {"ipBlock"}, peer
    assert peer["ipBlock"] == {"cidr": cidr}, peer
    assert rule["ports"] == [{"protocol": "TCP", "port": 443}], rule["ports"]
INNER
)

echo "== 2. the Gateway admits attempt namespaces and nothing else"
assert "one Ingress policy in platform, selecting the Gateway pod, with exactly one attempt-namespace source and one TCP port" "$gateway_policy_check"

assert "the chart creates no Namespace, Deployment, or Service (the install owns those)" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert {d["kind"] for d in docs} == {"NetworkPolicy"}, sorted({d["kind"] for d in docs})
'

echo "== 3. the Gateway's own egress is DNS plus the provider the operator names"
assert "a DNS egress policy selecting the Gateway pod, in the Gateway namespace, on the configured port" "$gateway_egress_check"

if render "$workdir/provider" \
  --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":443,"except":["198.51.100.0/24"]},{"cidr":"198.18.0.0/15","port":8443},{"cidr":"2001:db8::/32","port":9443,"except":["2001:db8:1::/48"]}]'; then
  pass "helm template renders operator-stated provider destinations"
else
  fail "helm template failed for operator-stated provider destinations"
fi

assert "each provider destination — IPv4 or IPv6 — is one TCP ipBlock rule on that destination's port, with its except list intact" "$gateway_provider_check" "$workdir/provider/manifest.json"

# The full, compressed, and IPv4-embedded IPv6 forms all have to render. The IPv4 tail is where a
# loose regex would accept a leading-zero octet, so the valid forms are asserted beside the refusals
# below rather than assumed from the `2001:db8::/32` case.
if render "$workdir/ipv6-embedded" \
  --set-json 'egress.providerDestinations=[{"cidr":"::FFFF:192.0.2.1/128"},{"cidr":"0:0:0:0:0:ffff:192.0.2.1/128"},{"cidr":"::ffff:0:0:192.0.2.1/128"},{"cidr":"1::ffff:192.0.2.1/128"}]'; then
  pass "helm template renders full, compressed, and IPv4-embedded IPv6 destinations"
else
  fail "helm template failed for IPv4-embedded IPv6 destinations"
fi

assert "the IPv4-embedded IPv6 render has exactly the expected policies, with each CIDR preserved and one default-port TCP rule per destination" "$gateway_ipv6_embedded_check" "$workdir/ipv6-embedded/manifest.json"

echo "== 4. the namespace and port are configuration"
if render "$workdir/configured" \
  --set namespace=gateway-b \
  --set gateway.port=9090 \
  --set-json 'attemptNamespaces.matchLabels={"app.kubernetes.io/name":"forgefleet-workspace","forgefleet.io/scope":"attempt"}'; then
  pass "helm template renders a moved Gateway"
else
  fail "helm template failed for a moved Gateway"
fi

assert "a moved Gateway changes the rendered namespace, port, and attempt selector together" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
names = {d["metadata"]["name"] for d in docs}
assert names == {
    "gateway-check-forgefleet-gateway-ingress",
    "gateway-check-forgefleet-gateway-egress-dns",
}, names
p = next(d for d in docs if d["metadata"]["name"].endswith("-ingress"))
assert p["metadata"]["namespace"] == "gateway-b", p["metadata"]["namespace"]
assert all(d["metadata"]["namespace"] == "gateway-b" for d in docs), [d["metadata"]["namespace"] for d in docs]
src = p["spec"]["ingress"][0]["from"][0]
assert src["namespaceSelector"]["matchLabels"] == {
    "app.kubernetes.io/name": "forgefleet-workspace",
    "app.kubernetes.io/managed-by": "forgefleet",
    "forgefleet.io/scope": "attempt",
}, src["namespaceSelector"]["matchLabels"]
assert p["spec"]["ingress"][0]["ports"] == [{"protocol": "TCP", "port": 9090}], p["spec"]["ingress"][0]["ports"]
' "$workdir/configured/manifest.json"

echo "== 5. the chart refuses an unsafe render"
refuse_render() {
  local description="$1"
  shift
  if helm template "$release" "$chart" "$@" >/dev/null 2>&1; then
    fail "render succeeded when it should be refused: $description"
  else
    pass "render refused: $description"
  fi
}

refuse_render "a missing attempt selector (would admit every namespace)" --set-json 'attemptNamespaces=null'
refuse_render "a missing Gateway pod selector (would target every pod in the namespace)" --set-json 'gateway=null'
refuse_render "a zero Gateway port (would render a rule that admits nothing)" --set gateway.port=0
refuse_render "a Gateway port above 65535" --set gateway.port=70000
refuse_render "a blank Gateway namespace" --set namespace=
refuse_render "a malformed Gateway namespace (would render an invalid namespace)" --set 'namespace=Bad Namespace!'
refuse_render "a numeric Gateway namespace (would render a YAML integer)" --set namespace=123
refuse_render "a blank DNS namespace (would render a selector nobody named)" --set egress.dns.namespace=
refuse_render "a malformed DNS namespace (would render an invalid label value)" --set 'egress.dns.namespace=Bad Namespace!'
refuse_render "a numeric DNS namespace (would render a YAML integer)" --set egress.dns.namespace=123
refuse_render "a boolean Gateway port (would coerce to 1)" --set gateway.port=true
refuse_render "a fractional Gateway port (would truncate)" --set-json gateway.port=443.5
refuse_render "a zero DNS port (would leave the Gateway unable to resolve its provider)" --set egress.dns.port=0
refuse_render "a boolean DNS port (would coerce to 1)" --set egress.dns.port=true
refuse_render "a fractional DNS port (would truncate)" --set-json egress.dns.port=53.5
refuse_render "a DNS port above 65535" --set egress.dns.port=70000
refuse_render "a provider destination with no cidr (would render an ipBlock nobody stated)" --set-json 'egress.providerDestinations=[{"port":443}]'
refuse_render "a provider destination with a malformed cidr (would render an ipBlock the API server rejects)" --set-json 'egress.providerDestinations=[{"cidr":"not-a-cidr","port":443}]'
refuse_render "a provider destination with an out-of-range prefix (would render an invalid cidr)" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/33","port":443}]'
refuse_render "a provider destination whose except is not a cidr" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","except":["not-a-cidr"]}]'
refuse_render "a provider destination whose except is a different address family" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","except":["2001:db8::/32"]}]'
refuse_render "a provider destination with a zero port" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":0}]'
refuse_render "a provider destination with a boolean port (would coerce to 1)" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":true}]'
refuse_render "a provider destination with a fractional port (would truncate)" --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":443.5}]'
refuse_render "an IPv4-mapped IPv6 cidr with a leading-zero octet" --set-json 'egress.providerDestinations=[{"cidr":"::ffff:192.168.01.1/128"}]'
refuse_render "an IPv4-mapped IPv6 cidr with a leading-zero last octet" --set-json 'egress.providerDestinations=[{"cidr":"::ffff:192.168.1.01/128"}]'
refuse_render "a numeric Gateway pod label value (would render a YAML integer)" --set-json 'gateway.podLabels={"app.kubernetes.io/name":123}'
refuse_render "a numeric attempt namespace label value (would render a YAML integer)" --set-json 'attemptNamespaces.matchLabels={"team":123}'
refuse_render "a numeric common label value (would render a YAML integer)" --set-json 'commonLabels={"team":123}'
refuse_render "a Gateway pod label map that is not a map" --set-json 'gateway.podLabels=["app.kubernetes.io/name"]'

echo "== 6. the assertions discriminate (negative controls)"
control() {
  local description="$1" mutation="$2" snippet="$3" base="${4:-$workdir/base/manifest.json}"
  local file="$workdir/control-$RANDOM.json"
  python3 - "$base" "$file" <<PY
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
p = next(d for d in docs if d["metadata"]["name"].endswith("-ingress"))
$mutation
json.dump(docs, open(sys.argv[2], "w"))
PY
  if python3 - "$file" <<<"$snippet" >/dev/null 2>&1; then
    fail "negative control passed when it should fail: $description"
  else
    pass "negative control rejected: $description"
  fi
}

control "empty namespace selector (would admit every namespace)" '
p["spec"]["ingress"][0]["from"][0]["namespaceSelector"]["matchLabels"] = {}
' "$gateway_policy_check"

control "source without a namespaceSelector (would admit every pod)" '
p["spec"]["ingress"][0]["from"] = [{}]
' "$gateway_policy_check"

control "source with a podSelector instead of a namespaceSelector" '
p["spec"]["ingress"][0]["from"] = [{"podSelector": {}}]
' "$gateway_policy_check"

control "an ipBlock source (would admit a CIDR, not a namespace)" '
p["spec"]["ingress"][0]["from"] = [{"ipBlock": {"cidr": "0.0.0.0/0"}}]
' "$gateway_policy_check"

control "a second source (the Gateway would be open to another namespace)" '
p["spec"]["ingress"][0]["from"].append({"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "default"}}})
' "$gateway_policy_check"

control "a widened attempt selector (would admit namespaces the Worker did not create)" '
p["spec"]["ingress"][0]["from"][0]["namespaceSelector"]["matchLabels"]["kubernetes.io/metadata.name"] = "default"
' "$gateway_policy_check"

control "an empty Gateway pod selector (would target every pod in the namespace)" '
p["spec"]["podSelector"] = {}
' "$gateway_policy_check"

control "an Ingress policy that also claims Egress (would blur the two halves)" '
p["spec"]["policyTypes"].append("Egress")
' "$gateway_policy_check"

control "the wrong port (would silently close the Gateway to attempts)" '
p["spec"]["ingress"][0]["ports"][0]["port"] = 8443
' "$gateway_policy_check"

# The egress half has its own controls: a rule that is right about direction can still be wrong about
# who it applies to, how wide it reaches, or whether the operator ever stated it at all.
control "a DNS allow with an empty namespace selector (would resolve through every namespace)" '
next(d for d in docs if d["metadata"]["name"].endswith("-egress-dns"))["spec"]["egress"][0]["to"][0]["namespaceSelector"]["matchLabels"] = {}
' "$gateway_egress_check"

control "a DNS allow on a second namespace (would let a namespace that answers answer)" '
next(d for d in docs if d["metadata"]["name"].endswith("-egress-dns"))["spec"]["egress"][0]["to"].append({"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "default"}}})
' "$gateway_egress_check"

control "a DNS allow on a port nobody configured" '
next(d for d in docs if d["metadata"]["name"].endswith("-egress-dns"))["spec"]["egress"][0]["ports"][0]["port"] = 5353
' "$gateway_egress_check"

control "an empty Gateway pod selector on the DNS policy (would apply to every pod in the namespace)" '
next(d for d in docs if d["metadata"]["name"].endswith("-egress-dns"))["spec"]["podSelector"] = {}
' "$gateway_egress_check"

control "an egress policy that also claims Ingress (would admit attempts to the DNS policy)" '
next(d for d in docs if d["metadata"]["name"].endswith("-egress-dns"))["spec"]["policyTypes"].append("Ingress")
' "$gateway_egress_check"

control "an extra permissive policy nobody asked for (would widen the Gateway's network)" '
docs.append({
    "apiVersion": "networking.k8s.io/v1",
    "kind": "NetworkPolicy",
    "metadata": {"name": "gateway-check-forgefleet-gateway-monitoring", "namespace": "platform"},
    "spec": {
        "podSelector": {},
        "policyTypes": ["Ingress"],
        "ingress": [{"from": [{"namespaceSelector": {}}]}],
    },
})
' "$gateway_policy_check"

control "a provider allow the default install never configured (would open 0.0.0.0/0)" '
docs.append({
    "apiVersion": "networking.k8s.io/v1",
    "kind": "NetworkPolicy",
    "metadata": {"name": "gateway-check-egress-provider", "namespace": "platform"},
    "spec": {
        "podSelector": {"matchLabels": {"app.kubernetes.io/name": "forgefleet-gateway"}},
        "policyTypes": ["Egress"],
        "egress": [{"to": [{"ipBlock": {"cidr": "0.0.0.0/0"}}],
                    "ports": [{"protocol": "TCP", "port": 443}]}],
    },
})
' "$gateway_egress_check"

control "an extra permissive policy on the IPv4-embedded IPv6 render" '
docs.append({
    "apiVersion": "networking.k8s.io/v1",
    "kind": "NetworkPolicy",
    "metadata": {"name": "gateway-check-forgefleet-gateway-ffff", "namespace": "platform"},
    "spec": {
        "podSelector": {},
        "policyTypes": ["Ingress"],
        "ingress": [{"from": [{"namespaceSelector": {}}]}],
    },
})
' "$gateway_ipv6_embedded_check" "$workdir/ipv6-embedded/manifest.json"

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures assertion(s) failed" >&2
  exit 1
fi
echo "All gateway chart assertions passed."
