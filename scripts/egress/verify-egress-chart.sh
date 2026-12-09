#!/usr/bin/env bash
# Verify the egress proxy chart (SPEC §17 SEC-02/SEC-03; docs/egress-profiles.md EG-14).
#
# Two halves, because a chart can be wrong in two different ways:
#
#   1. Static assertions on `helm template`. Each property below is one the security case
#      depends on, so removing it must fail this script. Section 4 proves that by handing each
#      assertion a deliberately broken manifest and requiring it to reject one — the same
#      "assert the negative control fails" shape as scripts/m0/verify-buildkit-sandbox.sh.
#   2. A live Squid run of the *rendered* base config with the chart's placeholder ACL. The
#      proxy must refuse an approved-looking CONNECT and a plain-HTTP request. That is the
#      fail-closed claim (EG-14), asserted rather than assumed. A control run relaxes the
#      terminal deny and shows the same CONNECT succeeding, so a 403 is the policy talking,
#      not the network. A final run with an empty include directory proves why the chart
#      always mounts a placeholder: Squid treats an empty include glob as fatal, which is a
#      crash, not a deny.
#
# Requires: helm, docker, ruby (stdlib YAML only), bash. No cluster, no credential.
#
# What this does NOT prove: EG-01/EG-02 — a real workload reaching an allowed host through a
# real cluster's NetworkPolicy. That needs a cluster and belongs to the issue that has one.
#
#   ./scripts/egress/verify-egress-chart.sh

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo_root/charts/forgefleet-egress"
release="egress-check"
workdir="$(mktemp -d)"
container="forgefleet-egress-verify"

cleanup() {
  docker rm -f "$container" >/dev/null 2>&1 || true
  rm -rf "$workdir"
}
trap cleanup EXIT

pass() { printf '  PASS  %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1"; failures=$((failures + 1)); }
failures=0

# Flatten a multi-document YAML stream to a JSON array. Ruby's YAML (psych) is stdlib and is
# present on macOS and on the GitHub-hosted runners, where Python's yaml module is not
# guaranteed, so the render is converted with Ruby and asserted with Python's stdlib only.
yaml_to_json() {
  ruby -ryaml -rjson -e 'puts JSON.generate(YAML.load_stream($stdin.read).compact)'
}

# Render the chart with the given arguments and index it. The default install is the one that
# must be safe, so the base render passes no --set.
render() {
  local dir="$1"
  shift
  mkdir -p "$dir"
  helm template "$release" "$chart" "$@" > "$dir/manifest.yaml"
  yaml_to_json < "$dir/manifest.yaml" > "$dir/manifest.json"
}

# assert <description> <python snippet> [manifest.json]
# The snippet reads the JSON array from argv[1] and must exit non-zero to signal failure.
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

echo "== 2. the chart adds objects to platform and creates no namespace"
assert "every object is namespaced to platform" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
bad = ["{}/{}".format(d["kind"], d["metadata"]["name"]) for d in docs
       if d["metadata"].get("namespace") != "platform"]
assert not bad, bad
'
assert "the chart does not create a Namespace (the foundation chart owns it)" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert not [d for d in docs if d["kind"] == "Namespace"]
'

echo "== 3. each property the security case depends on holds"

assert "the proxy Deployment rendered" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert len([d for d in docs if d["kind"] == "Deployment"]) == 1
'

assert "pod is non-root, without host namespaces, and mounts no service-account token" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
assert pod["automountServiceAccountToken"] is False, "token would be automounted"
assert pod["securityContext"]["runAsNonRoot"] is True
assert pod["securityContext"]["seccompProfile"]["type"] == "RuntimeDefault"
for host in ("hostNetwork", "hostPID", "hostIPC"):
    assert not pod.get(host, False), host
assert not any("hostPath" in v for v in pod["volumes"]), "hostPath volume"
'

assert "container is read-only, capability-free, unprivileged, with limits, on a pinned image" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
c = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]
sc = c["securityContext"]
assert sc["readOnlyRootFilesystem"] is True
assert sc["allowPrivilegeEscalation"] is False
assert "ALL" in sc["capabilities"]["drop"]
assert c["resources"]["limits"], "no limit"
assert c["resources"]["requests"], "no request"
assert not any("hostPort" in p for p in c.get("ports", [])), "hostPort"
assert "@sha256:" in c["image"], "image must be pinned by digest"
'

assert "the container runs Squid directly, in the foreground, from the rendered config" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
c = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]
assert c["command"] == ["/usr/sbin/squid-gnutls"], c["command"]
assert "-N" in c["args"], c["args"]
assert "/etc/squid/base/squid.conf" in c["args"]
'

assert "the configured proxy port matches the Squid http_port line" '
import json, re, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
deploy = [d for d in docs if d["kind"] == "Deployment"][0]
container = deploy["spec"]["template"]["spec"]["containers"][0]
port = container["ports"][0]["containerPort"]
conf = [d for d in docs if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]][0]["data"]["squid.conf"]
declared = int(re.search(r"^http_port (\d+)$", conf, re.MULTILINE).group(1))
assert port == declared, (port, declared)
'

assert "the always-mounted placeholder has a non-optional source, so the include glob is never empty" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
sources = [v for v in pod["volumes"] if "projected" in v][0]["projected"]["sources"]
always = [s for s in sources if s.get("configMap", {}).get("optional") is not True]
assert always, "no non-optional source"
names = [s["configMap"]["name"] for s in always]
placeholder = [d for d in docs if d["kind"] == "ConfigMap" and d["metadata"]["name"] in names]
assert placeholder, "the always-mounted ConfigMap is not rendered"
assert any(f.endswith(".conf") for cm in placeholder for f in cm["data"]), "it holds no *.conf"
'

assert "the base config has no blanket allow and ends with a terminal deny all" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
conf = [d for d in docs if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]][0]["data"]["squid.conf"]
body = [l.strip() for l in conf.splitlines() if l.strip() and not l.strip().startswith("#")]
assert body[-1] == "http_access deny all", body[-3:]
assert "http_access allow" not in conf, "a blanket allow in the base config"
assert "include /etc/squid/acl.d/*.conf" in conf
assert "http_access deny !forgefleet_connect" in conf, "CONNECT must be mandatory"
'

assert "the base config refuses IP literals and prohibited ranges before any allow" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
conf = [d for d in docs if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]][0]["data"]["squid.conf"]
for needle in ("dstdom_regex", "acl forgefleet_private dst", "169.254.0.0/16"):
    assert needle in conf, needle
'

# Defined before the controls that reference it, and used by both the section-5 assertion and
# its negative control, so a `from: [{}]` regression cannot pass one and fail the other.
ingress_peers_check=$(cat <<'INNER'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
p = [d for d in docs if d["kind"] == "NetworkPolicy" and "Ingress" in d["spec"]["policyTypes"]][0]
peers = []
for rule in p["spec"]["ingress"]:
    for src in rule["from"]:
        assert "podSelector" not in src and "ipBlock" not in src, src
        labels = src["namespaceSelector"]["matchLabels"]
        assert set(labels) == {"kubernetes.io/metadata.name"}, labels
        peers.append(labels["kubernetes.io/metadata.name"])
assert peers == ["platform"], peers
INNER
)

echo "== 4. the assertions discriminate (negative controls)"
# Each control is the base render with one security property broken. The matching assertion
# must reject it. If a broken manifest still passes, that assertion proves nothing.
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

control "automounted service-account token" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["automountServiceAccountToken"] = True
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
assert pod["automountServiceAccountToken"] is False
'

control "writable root filesystem" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["containers"][0]["securityContext"]["readOnlyRootFilesystem"] = False
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
c = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]
assert c["securityContext"]["readOnlyRootFilesystem"] is True
'

control "missing resource limit" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["containers"][0]["resources"].pop("limits")
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
c = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]
assert c["resources"]["limits"]
'

control "hostPort present" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["containers"][0]["ports"][0]["hostPort"] = 3128
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
c = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]
assert not any("hostPort" in p for p in c.get("ports", []))
'

control "a blanket allow added to the base config" '
for d in docs:
    if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]:
        d["data"]["squid.conf"] = d["data"]["squid.conf"].replace(
            "http_access deny all\n", "http_access allow all\n")
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
conf = [d for d in docs if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]][0]["data"]["squid.conf"]
body = [l.strip() for l in conf.splitlines() if l.strip() and not l.strip().startswith("#")]
assert body[-1] == "http_access deny all", body[-1:]
'

control "a pod that runs as root" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["securityContext"]["runAsNonRoot"] = False
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
assert pod["securityContext"]["runAsNonRoot"] is True
'

control "a missing seccomp profile" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["securityContext"].pop("seccompProfile")
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
assert pod["securityContext"]["seccompProfile"]["type"] == "RuntimeDefault"
'

control "host networking enabled" '
for d in docs:
    if d["kind"] == "Deployment":
        d["spec"]["template"]["spec"]["hostNetwork"] = True
' '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
assert not pod.get("hostNetwork", False)
'

# The P2 gap in miniature: an ingress peer of `{}` allows every pod in the cluster.
control "an ingress peer with no namespace selector" '
for d in docs:
    if d["kind"] == "NetworkPolicy" and "Ingress" in d["spec"]["policyTypes"]:
        d["spec"]["ingress"] = [{"from": [{}], "ports": [{"protocol": "TCP", "port": 3128}]}]
' "$ingress_peers_check"

echo "== 5. the chart owns the proxy's NetworkPolicy and widens nothing"
assert "each NetworkPolicy selects the proxy pod, not the whole namespace" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
policies = [d for d in docs if d["kind"] == "NetworkPolicy"]
assert policies, "no NetworkPolicy rendered"
for p in policies:
    sel = p["spec"]["podSelector"].get("matchLabels", {})
    assert sel.get("app.kubernetes.io/component") == "egress-proxy", sel
    assert p["spec"]["policyTypes"], p["metadata"]["name"]
'
assert "an ingress allow exists for the proxy port only" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
ingress = [p for p in docs if p["kind"] == "NetworkPolicy" and "Ingress" in p["spec"]["policyTypes"]]
assert ingress, "no ingress policy"
ports = {(r["ports"][0]["port"], r["ports"][0]["protocol"])
         for p in ingress for r in p["spec"]["ingress"]}
assert ports == {(3128, "TCP")}, ports
'

assert "ingress peers are namespace selectors naming exactly the configured clients" "$ingress_peers_check"

# The client list must actually flow through the template, not be a constant that happens to
# match the default. Two namespaces, asserted on the rendered policy.
render "$workdir/two-clients" --set-json 'egress.clientNamespaces=["platform","second-ns"]'
assert "the configured client list reaches the rendered ingress peers" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
p = [d for d in docs if d["kind"] == "NetworkPolicy" and "Ingress" in d["spec"]["policyTypes"]][0]
peers = [src["namespaceSelector"]["matchLabels"]["kubernetes.io/metadata.name"]
         for rule in p["spec"]["ingress"] for src in rule["from"]]
assert peers == ["platform", "second-ns"], peers
' "$workdir/two-clients/manifest.json"

# The `{{- else }} ingress: []` branch must still deny, not fall back to an open policy.
render "$workdir/no-clients" --set-json 'egress.clientNamespaces=[]'
assert "an empty client list denies all ingress rather than allowing every peer" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
p = [d for d in docs if d["kind"] == "NetworkPolicy" and "Ingress" in d["spec"]["policyTypes"]][0]
assert "Ingress" in p["spec"]["policyTypes"]
assert p["spec"]["ingress"] == [], p["spec"]["ingress"]
' "$workdir/no-clients/manifest.json"
assert "no internet egress rule is rendered from the default values" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert not [p for p in docs if p["kind"] == "NetworkPolicy"
            and p["metadata"]["name"].endswith("egress-internet")]
'

# The internet-egress branch is never rendered by the default values, so a broken `except:`
# indentation would pass silently. Render it with a destination and assert the whole shape.
render "$workdir/internet" --set-json 'egress.internetDestinations=[{"cidr":"140.82.0.0/16","except":["10.0.0.0/8","169.254.0.0/16"]}]'
assert "an explicit destination renders one narrow internet-egress rule" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
rules = [p for p in docs if p["kind"] == "NetworkPolicy"
         and p["metadata"]["name"].endswith("egress-internet")]
assert len(rules) == 1, len(rules)
egress = rules[0]["spec"]["egress"]
assert len(egress) == 1, egress
block = egress[0]["to"][0]["ipBlock"]
assert block["cidr"] == "140.82.0.0/16", block
assert block["except"] == ["10.0.0.0/8", "169.254.0.0/16"], block
assert egress[0]["ports"] == [{"protocol": "TCP", "port": 443}], egress[0]["ports"]
' "$workdir/internet/manifest.json"
assert "the internet-egress rule selects only the proxy pod" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
rule = [p for p in docs if p["kind"] == "NetworkPolicy"
        and p["metadata"]["name"].endswith("egress-internet")][0]
sel = rule["spec"]["podSelector"]["matchLabels"]
assert sel.get("app.kubernetes.io/component") == "egress-proxy", sel
' "$workdir/internet/manifest.json"
assert "the proxy is a ClusterIP Service, never NodePort or LoadBalancer" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
svc = [d for d in docs if d["kind"] == "Service"][0]
assert svc["spec"]["type"] == "ClusterIP", svc["spec"]["type"]
'

echo "== 6. the rendered base config runs unprivileged and denies with no compiled ACL"
if ! docker info >/dev/null 2>&1; then
  fail "docker is required for the live fail-closed check"
else
  image="$(python3 - "$workdir/base/manifest.json" <<'PY'
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
print([d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]["containers"][0]["image"])
PY
)"

  # Extract the rendered bytes a cluster would run — the ConfigMap data, not files/ — and the
  # placeholder ACLs the Deployment always mounts.
  mkdir -p "$workdir/acl.d"
  python3 - "$workdir/base/manifest.json" "$workdir" <<'PY'
import json, os, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
config = [d for d in docs if d["kind"] == "ConfigMap" and "squid.conf" in d["data"]][0]
open(os.path.join(sys.argv[2], "squid.conf"), "w").write(config["data"]["squid.conf"])
pod = [d for d in docs if d["kind"] == "Deployment"][0]["spec"]["template"]["spec"]
always = [s["configMap"]["name"] for v in pod["volumes"] if "projected" in v
          for s in v["projected"]["sources"] if s.get("configMap", {}).get("optional") is not True]
for name in always:
    cm = next(d for d in docs if d["kind"] == "ConfigMap" and d["metadata"]["name"] == name)
    for filename, body in cm["data"].items():
        open(os.path.join(sys.argv[2], "acl.d", filename), "w").write(body)
PY

  # start_proxy <acl-dir> starts the proxy with the same restrictions the Deployment declares.
  start_proxy() {
    docker rm -f "$container" >/dev/null 2>&1 || true
    docker run -d --name "$container" \
      --user 13:13 --read-only --cap-drop ALL --security-opt no-new-privileges \
      --tmpfs /var/tmp/squid -p 127.0.0.1:0:3128 \
      -v "$workdir/squid.conf:/etc/squid/squid.conf:ro" \
      -v "$1:/etc/squid/acl.d:ro" \
      --entrypoint /usr/sbin/squid-gnutls "$image" -N -f /etc/squid/squid.conf -d1 >/dev/null
  }

  start_proxy "$workdir/acl.d" || true
  port="$(docker port "$container" 3128/tcp 2>/dev/null | sed 's/.*://' || true)"

  # probe <request> sends one HTTP request over bash's /dev/tcp and prints the status line.
  # bash's built-in TCP is used instead of `nc`: the two netcat flavours disagree on flags
  # (-z, -q, -w), and the GitHub runner's default is not the macOS one.
  probe() {
    exec 3<>"/dev/tcp/127.0.0.1/$port" || return 1
    # The write can lose a race with Squid closing the socket (see wait_ready), and bash then
    # prints "printf: write error: Broken pipe" and skips the rest of the function. Swallow
    # both that error and a read on a reset socket, so a probe reports "no response" instead
    # of aborting the check.
    printf '%s\r\nHost: %s\r\nConnection: close\r\n\r\n' \
      "$1" "$(awk '{print $2}' <<<"$1")" >&3 2>/dev/null || true
    # A bound on the read, not just on the attempt count: a port that accepts the connection but
    # never sends a status line (Squid hung, a half-open connection, a resolver stall) would
    # otherwise block here until the workflow timeout. An empty response on timeout keeps the
    # readiness loop's 30 attempts the real bound.
    local response=""
    if ! IFS= read -r -t 5 response <&3 2>/dev/null; then
      response=""
    fi
    printf '%s\n' "$response"
    exec 3<&- 3>&-
  }

  # wait_ready waits until the proxy answers a request, not merely until the published port
  # accepts a connection. docker-proxy starts listening on the host as soon as the container
  # starts, so a bare TCP connect succeeds while Squid inside is still initialising; whatever
  # is sent next is written to a closed socket and lost. That race made the control run fail
  # with "printf: write error: Broken pipe" while every static assertion had already passed.
  wait_ready() {
    port="$1"
    local line
    for _ in $(seq 1 30); do
      # Any HTTP status line means Squid is parsing requests. A plain-HTTP request is used so
      # this needs no upstream: the base config refuses it without resolving or connecting.
      line="$(probe 'GET http://forgefleet.invalid/ HTTP/1.1' || true)"
      if [[ -n "$line" ]]; then return 0; fi
      sleep 1
    done
    return 1
  }

  if ! docker ps --filter "name=$container" --format '{{.Status}}' | grep -q '^Up'; then
    fail "the rendered base config failed to start"
    docker logs "$container" 2>&1 | tail -5 | sed 's/^/        /'
  elif ! wait_ready "$port"; then
    fail "the proxy never answered a request"
    docker logs "$container" 2>&1 | tail -5 | sed 's/^/        /'
  else
    pass "the rendered base config starts unprivileged, read-only, with the placeholder ACL"

    if probe 'CONNECT github.com:443 HTTP/1.1' | grep -q ' 403 '; then
      pass "CONNECT to a plausible approved host is denied with no compiled ACL"
    else
      fail "CONNECT was not denied with no compiled ACL"
    fi

    if probe 'CONNECT example.com:8443 HTTP/1.1' | grep -q ' 403 '; then
      pass "CONNECT on a port other than 443 is denied"
    else
      fail "CONNECT on a non-443 port was not denied"
    fi

    if probe 'CONNECT 10.0.0.1:443 HTTP/1.1' | grep -q ' 403 '; then
      pass "CONNECT to an IP literal is denied"
    else
      fail "an IP-literal CONNECT was not denied"
    fi

    if probe 'GET http://github.com/ HTTP/1.1' | grep -Eq ' (400|403) '; then
      pass "a plain-HTTP request is refused (CONNECT only)"
    else
      fail "plain HTTP was not refused"
    fi
  fi

  # Positive control for the live deny: the same rendered config with the terminal deny turned
  # into an allow must let the same CONNECT through. Without this, a 403 could come from the
  # network rather than the policy, and section 6 would prove nothing.
  cp "$workdir/squid.conf" "$workdir/squid-permissive.conf"
  python3 - "$workdir/squid-permissive.conf" <<'PY2'
import sys
path = sys.argv[1]
text = open(path).read()
assert "http_access deny all\n" in text
open(path, "w").write(text.replace("http_access deny all\n", "http_access allow all\n"))
PY2
  docker rm -f "$container" >/dev/null 2>&1 || true
  docker run -d --name "$container" \
    --user 13:13 --read-only --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /var/tmp/squid -p 127.0.0.1:0:3128 \
    -v "$workdir/squid-permissive.conf:/etc/squid/squid.conf:ro" \
    -v "$workdir/acl.d:/etc/squid/acl.d:ro" \
    --entrypoint /usr/sbin/squid-gnutls "$image" -N -f /etc/squid/squid.conf -d1 >/dev/null
  port="$(docker port "$container" 3128/tcp 2>/dev/null | sed 's/.*://' || true)"
  response=""
  control_ok=false
  if wait_ready "$port"; then
    # Retried: the tunnel needs an outbound connection to github.com:443, which can be slow on
    # a cold runner even though it has egress. The last response is printed on failure so a
    # network outage is distinguishable from a policy change.
    for _ in $(seq 1 5); do
      response="$(probe 'CONNECT github.com:443 HTTP/1.1' || true)"
      if grep -q ' 200 ' <<<"$response"; then control_ok=true; break; fi
      sleep 1
    done
    if [[ "$control_ok" != true ]]; then
      printf '        last response: %s\n' "${response:-<none>}"
    fi
  fi
  if [[ "$control_ok" == true ]]; then
    pass "control run: the same CONNECT succeeds when the terminal deny is relaxed"
  else
    fail "control run did not succeed; the deny assertions prove nothing"
  fi

  # Empty include directory: the glob matches nothing and Squid refuses to start. This is the
  # crash the chart's placeholder exists to prevent, so it is asserted to be load-bearing.
  mkdir -p "$workdir/empty-acl.d"
  docker rm -f "$container" >/dev/null 2>&1 || true
  start_proxy "$workdir/empty-acl.d" || true
  sleep 3
  if docker ps --filter "name=$container" --format '{{.Status}}' | grep -q '^Up'; then
    fail "an empty include directory did not stop Squid (the placeholder would be pointless)"
  else
    pass "an empty include directory is fatal, which is why the chart always mounts a placeholder"
  fi
fi

echo
if [[ "$failures" -ne 0 ]]; then
  echo "egress chart verification FAILED ($failures check(s))"
  exit 1
fi

echo "egress chart verification PASSED"
