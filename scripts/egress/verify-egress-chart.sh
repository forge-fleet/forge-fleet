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
assert "no internet egress rule is rendered from the default values" '
import json, sys
docs = [d for d in json.load(open(sys.argv[1])) if d]
assert not [p for p in docs if p["kind"] == "NetworkPolicy"
            and p["metadata"]["name"].endswith("egress-internet")]
'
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
    printf '%s
Host: %s
Connection: close

' "$1" "$(awk '{print $2}' <<<"$1")" >&3
    head -1 <&3
    exec 3<&- 3>&-
  }

  ready=false
  for _ in $(seq 1 30); do
    if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then ready=true; break; fi
    sleep 1
  done

  if ! docker ps --filter "name=$container" --format '{{.Status}}' | grep -q '^Up'; then
    fail "the rendered base config failed to start"
    docker logs "$container" 2>&1 | tail -5 | sed 's/^/        /'
  elif [[ "$ready" != true ]]; then
    fail "the proxy never accepted a connection"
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
  for _ in $(seq 1 30); do
    if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then break; fi
    sleep 1
  done
  if probe 'CONNECT github.com:443 HTTP/1.1' | grep -q ' 200 '; then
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
