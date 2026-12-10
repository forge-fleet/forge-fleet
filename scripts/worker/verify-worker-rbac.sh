#!/usr/bin/env bash
# Verify the Worker chart's cluster authority (SPEC §6.1, §17 SEC-02; ADR-0028; issue #76).
#
# The Worker proves what it may do with a SelfSubjectAccessReview before it registers or claims, and a 403 on any call
# surfaces as a refusal rather than a partial provision. That probe is only as good as the Role it is checked against, so
# this script renders the chart and compares its rules with the permission list the Worker itself holds. The list is read
# out of the source, not restated here: a second copy in a script is the drift the gate exists to catch.
#
# Two directions are asserted, and a third is the negative control that proves the comparison can fail:
#
#   1. Every permission the Worker asks for is granted by the rendered ClusterRole.
#   2. The `batch/jobs` grant the install criteria name is present, with create, get, and delete.
#   3. Removing one verb from a rendered rule makes the check fail — a check that only printed "looks fine" would pass a
#      Role with no rules at all.
#
# Requires: helm, ruby (stdlib YAML/JSON), bash. No cluster, no credential.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo_root/charts/forgefleet-worker"
source_file="$repo_root/src/ForgeFleet.Worker/KubernetesWorkspaceCluster.cs"
release="worker-check"
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

pass() { printf '  PASS  %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1"; failures=$((failures + 1)); }
failures=0

echo "== 1. render the Worker chart"
if ! helm lint "$chart" >"$workdir/lint.txt" 2>&1; then
  fail "helm lint failed"
  sed 's/^/        /' "$workdir/lint.txt"
fi

helm template "$release" "$chart" >"$workdir/manifest.yaml"
ruby -ryaml -rjson -e 'puts JSON.generate(YAML.load_stream(File.read(ARGV[0])).compact)' \
  "$workdir/manifest.yaml" >"$workdir/manifest.json"
pass "helm template renders"

# The permissions the Worker asks for, extracted from the one array it iterates. A grep rather than a parse: the shape is
# `new("group", "verb", "resource", "namespace")`, and a parser for C# would be a dependency this check does not need.
ruby -e '
  text = File.read(ARGV[0])

  # The verb and resource names are constants, so the gate resolves them rather than requiring literals in the array:
  # `private const string VerbGet = "get";` and `new(NetworkingGroup, VerbGet, ResourceNetworkPolicies, Namespaced)`.
  # A constant that cannot be resolved is a hard failure, not a skipped row — a gate that quietly extracted nothing would
  # pass a Role with no rules at all, which is the failure its negative control exists to catch.
  constants = text.scan(/(?:private|public|internal)?\s*const\s+string\s+(\w+)\s*=\s*"([^"]*)";/)
                  .to_h
  constants["Namespaced"] ||= ""

  resolve = ->(token) do
    token = token.strip
    return token[1..-2] if token.start_with?("\"") && token.end_with?("\"")
    return token if token == "null"
    constants.fetch(token) { abort("unresolved constant #{token} in the permission list") }
  end

  block = text[/RequiredPermissions\s*=\s*\[(.*?)\];/m, 1] or abort("RequiredPermissions array not found")
  rows = block.scan(/new\(([^)]*)\)/)
  abort("RequiredPermissions array has no entries") if rows.empty?

  rows.each do |arguments|
    parts = arguments[0].split(",").map { |part| part.strip }
    abort("unexpected permission arity: #{arguments[0]}") unless parts.length == 4
    group, verb, resource, = parts
    puts [resolve.call(group), resolve.call(verb), resolve.call(resource)].join("|")
  end
' "$source_file" >"$workdir/required.txt"

if [[ ! -s "$workdir/required.txt" ]]; then
  fail "no permissions were extracted from $source_file; the array's shape changed and this gate is now blind"
fi
pass "$(wc -l <"$workdir/required.txt" | tr -d ' ') permissions read from the Worker source"

# The comparison. One implementation, used by the positive assertion and by the negative control.
check_rules() {
  ruby -rjson -e '
    docs = JSON.parse(File.read(ARGV[0]))
    role = docs.find { |d| d["kind"] == "ClusterRole" } or abort("no ClusterRole rendered")
    granted = role["rules"].flat_map { |rule|
      (rule["verbs"] || []).product(rule["apiGroups"] || [], rule["resources"] || [])
    }.map { |verb, group, resource| [group, verb, resource] }.uniq

    missing = []
    File.readlines(ARGV[1], chomp: true).each do |line|
      next if line.strip.empty?
      group, verb, resource = line.split("|")
      # The Worker asks a cluster-scoped SelfSubjectAccessReview for namespaces with group ""; a Role cannot scope that,
      # so the comparison is a subset test on the triple rather than an exact match of the document.
      missing << line unless granted.include?([group, verb, resource])
    end

    jobs = granted.select { |group, _verb, resource| group == "batch" && resource == "jobs" }.map { |_, verb, _| verb }
    %w[create get delete].each do |verb|
      missing << "batch|#{verb}|jobs" unless jobs.include?(verb)
    end

    unless missing.empty?
      warn "missing: #{missing.join(", ")}"
      exit 1
    end
  ' "$@"
}

echo "== 2. the rendered ClusterRole grants every permission the Worker proves"
if check_rules "$workdir/manifest.json" "$workdir/required.txt"; then
  pass "every required verb is present, and batch/jobs has create, get, and delete"
else
  fail "the rendered ClusterRole does not grant every permission the Worker asks for"
fi

echo "== 3. a rule with one verb removed fails the check (negative control)"
# The control edits the rendered manifest rather than the chart: the question is whether the comparison notices, and a
# `helm template --set` on a list would test Helm's merge instead. Removing `delete` from the namespaces rule is the verb
# a partial apply would leave out.
ruby -rjson -e '
  docs = JSON.parse(File.read(ARGV[0]))
  role = docs.find { |d| d["kind"] == "ClusterRole" } or abort("no ClusterRole rendered")
  rule = role["rules"].find { |r| (r["resources"] || []).include?("namespaces") } or abort("no namespaces rule")
  rule["verbs"] = rule["verbs"] - ["delete"]
  puts JSON.generate(docs)
' "$workdir/manifest.json" >"$workdir/broken.json"

if check_rules "$workdir/broken.json" "$workdir/required.txt" >/dev/null 2>&1; then
  fail "the check passed a ClusterRole with a verb removed; it does not discriminate"
else
  pass "negative control rejected: a missing namespace delete fails the gate"
fi

echo "== 4. the ClusterRole names no api group the Worker does not use"
# The Worker names namespaces, the objects a namespace holds, a storage class, and the attempt Job. The chart must not
# also grant an unrelated group, or the Role becomes a place to accumulate authorities nobody asked for. This asserts the
# closed set, so a future grant has to come with the code that uses it.
ruby -rjson -e '
  docs = JSON.parse(File.read(ARGV[0]))
  role = docs.find { |d| d["kind"] == "ClusterRole" } or abort("no ClusterRole rendered")
  allowed_groups = ["", "networking.k8s.io", "storage.k8s.io", "batch"]
  unexpected = role["rules"].flat_map { |rule|
    (rule["apiGroups"] || []).reject { |group| allowed_groups.include?(group) }
  }
  unless unexpected.empty?
    warn "unexpected api group(s): #{unexpected.uniq.join(", ")}"
    exit 1
  end
' "$workdir/manifest.json" && pass "the ClusterRole names no api group beyond the Worker's own" \
  || fail "the ClusterRole names an api group no Worker call uses"

echo
if [[ "$failures" -eq 0 ]]; then
  echo "All Worker RBAC assertions passed."
  exit 0
fi
echo "${failures} Worker RBAC assertion(s) failed."
exit 1
