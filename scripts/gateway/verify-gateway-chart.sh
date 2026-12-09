#!/usr/bin/env bash
# Verify the LLM Gateway ingress chart (SPEC §6.2, §17 SEC-03; docs/architecture/
# infrastructure-management.md §9.1).
#
# The Gateway side of the attempt <-> Gateway pair has one job: admit attempt namespaces and
# nothing else. This script renders the chart and asserts each property that job depends on,
# then breaks each property in turn and requires the assertion to reject it. The negative
# controls are the point: a test that only proves "the Gateway is reachable" would pass a
# policy that admits the whole cluster.
#
# Requires: helm, ruby (stdlib YAML/JSON), python3 (stdlib), bash. No cluster, no credential.
#
# What this does NOT prove: that a real attempt reaches the Gateway through a real cluster's
# NetworkPolicy, or that the Gateway image enforces budgets. Those need a cluster and the
# Gateway deployment itself; this chart only owns the ingress policy.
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
gateway_policy_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert [d["kind"] for d in docs] == ["NetworkPolicy"], [d["kind"] for d in docs]
p = docs[0]
assert p["metadata"]["namespace"] == "platform", p["metadata"]["namespace"]
assert p["metadata"]["name"].endswith("-ingress"), p["metadata"]["name"]

# Ingress only. An Egress policy here would be the Gateway's outbound path, which this chart does
# not own and which would silently change its behavior.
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
# are attempts, and its own outbound path is a separate policy.
ports = rules[0]["ports"]
assert len(ports) == 1, ports
assert ports[0] == {"protocol": "TCP", "port": 8080}, ports[0]
INNER
)

echo "== 2. the Gateway admits attempt namespaces and nothing else"
assert "one Ingress policy in platform, selecting the Gateway pod, with exactly one attempt-namespace source and one TCP port" "$gateway_policy_check"

assert "the chart creates no Namespace, Deployment, or Service (the install owns those)" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert [d["kind"] for d in docs] == ["NetworkPolicy"], [d["kind"] for d in docs]
'

echo "== 3. the namespace and port are configuration"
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
p = [d for d in json.load(open(sys.argv[1])) if d][0]
assert p["metadata"]["namespace"] == "gateway-b", p["metadata"]["namespace"]
src = p["spec"]["ingress"][0]["from"][0]
assert src["namespaceSelector"]["matchLabels"] == {
    "app.kubernetes.io/name": "forgefleet-workspace",
    "app.kubernetes.io/managed-by": "forgefleet",
    "forgefleet.io/scope": "attempt",
}, src["namespaceSelector"]["matchLabels"]
assert p["spec"]["ingress"][0]["ports"] == [{"protocol": "TCP", "port": 9090}], p["spec"]["ingress"][0]["ports"]
' "$workdir/configured/manifest.json"

echo "== 4. the chart refuses an unsafe render"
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

echo "== 5. the assertions discriminate (negative controls)"
control() {
  local description="$1" mutation="$2" snippet="$3"
  local file="$workdir/control-$RANDOM.json"
  python3 - "$workdir/base/manifest.json" "$file" <<PY
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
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
p = docs[0]["spec"]["ingress"][0]["from"][0]["namespaceSelector"]
p["matchLabels"] = {}
' "$gateway_policy_check"

control "source without a namespaceSelector (would admit every pod)" '
docs[0]["spec"]["ingress"][0]["from"] = [{}]
' "$gateway_policy_check"

control "source with a podSelector instead of a namespaceSelector" '
docs[0]["spec"]["ingress"][0]["from"] = [{"podSelector": {}}]
' "$gateway_policy_check"

control "an ipBlock source (would admit a CIDR, not a namespace)" '
docs[0]["spec"]["ingress"][0]["from"] = [{"ipBlock": {"cidr": "0.0.0.0/0"}}]
' "$gateway_policy_check"

control "a second source (the Gateway would be open to another namespace)" '
docs[0]["spec"]["ingress"][0]["from"].append({"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "default"}}})
' "$gateway_policy_check"

control "a widened attempt selector (would admit namespaces the Worker did not create)" '
docs[0]["spec"]["ingress"][0]["from"][0]["namespaceSelector"]["matchLabels"]["kubernetes.io/metadata.name"] = "default"
' "$gateway_policy_check"

control "an empty Gateway pod selector (would target every pod in the namespace)" '
docs[0]["spec"]["podSelector"] = {}
' "$gateway_policy_check"

control "an Egress policy type (would claim a path this chart does not own)" '
docs[0]["spec"]["policyTypes"].append("Egress")
' "$gateway_policy_check"

control "the wrong port (would silently close the Gateway to attempts)" '
docs[0]["spec"]["ingress"][0]["ports"][0]["port"] = 8443
' "$gateway_policy_check"

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures assertion(s) failed" >&2
  exit 1
fi
echo "All gateway chart assertions passed."
