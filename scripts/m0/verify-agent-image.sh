#!/usr/bin/env bash
# Verify the Pi agent image's security and configuration claims (issue #95, SPEC §17 SEC-06,
# §15 LLM-01, §18.1).
#
# The claims this proves are the ones a Dockerfile alone cannot:
#   1. No provider key and no `auth.json` are baked into the filesystem. A scan alone proves
#      nothing — an empty result is also what a broken scanner prints — so the scan runs twice: once
#      against the image, and once as a negative control against a canary planted in a container,
#      which must be found. Only then does "not found" mean something.
#   2. Pi reports the exact version the Dockerfile pins.
#   3. The generated config is a 0600 file in a 0700 directory, and the directory is gone after the
#      process exits.
#   4. The provider key is absent from the agent process's environment after the entrypoint.
#   5. `--no-approve` is in the argument vector, so a cloned repository cannot load its own
#      `.pi/extensions` and execute code on startup.
#
# Modes:
#   ./scripts/m0/verify-agent-image.sh                  build both targets, run the offline checks
#   ./scripts/m0/verify-agent-image.sh --with-completion
#                                                       also call a real OpenAI-compatible endpoint;
#                                                       needs PI_API_KEY and PI_BASE_URL
#
# Offline by default, so CI needs no credential. The completion is the only part that proves Pi can
# talk to a provider at all; SPEC §27 keeps that as `PoC required` until it has been run.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
image_pi="forgefleet/agent-pi:verify"
image_dotnet="forgefleet/agent-pi-dotnet:verify"
dockerfile="$repo_root/images/agent-pi/Dockerfile"
pin="$(grep -oE '^ARG PI_VERSION=[^ ]+' "$dockerfile" | cut -d= -f2)"

with_completion=false
if [[ "${1:-}" == "--with-completion" ]]; then
    with_completion=true
fi

failures=0
pass() { echo "  PASS  $*"; }
fail() { echo "  FAIL  $*"; failures=$((failures + 1)); }

echo "== building $image_pi (target pi)"
docker build --file "$dockerfile" --target pi --tag "$image_pi" "$repo_root/images/agent-pi" >/dev/null

echo "== building $image_dotnet (target dotnet)"
docker build --file "$dockerfile" --target dotnet --tag "$image_dotnet" "$repo_root/images/agent-pi" >/dev/null

echo "== pinned Pi version ${pin} is the installed one"
installed="$(docker run --rm --entrypoint pi "$image_pi" --version)"
if [[ "$installed" == "$pin" ]]; then
    pass "pi --version reports ${pin}"
else
    fail "pi --version reports '${installed}', the Dockerfile pins '${pin}'"
fi

echo "== the image runs as a non-root user"
uid="$(docker run --rm --entrypoint id "$image_pi" -u)"
if [[ "$uid" != "0" && -n "$uid" ]]; then
    pass "runs as uid ${uid}"
else
    fail "runs as uid '${uid}'"
fi

# One scanner, used by both the real check and the negative control, so the control exercises
# exactly the code that produces the image's "nothing found" answer.
#
# It scans the filesystems a secret could be planted in by this repository — configuration, home,
# binaries, the workspace — and not `/usr`, which is vendor runtime code covered by the pinned
# base image and the checksummed gh release rather than by this scan. Scanning vendor trees would
# only match npm's own documentation of key formats, which is a false positive that makes the gate
# unpassable.
scan_script='
    set -u
    found=0
    if grep -rIlE "BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY|sk-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{20,}" \
            /etc /home /root /opt /workspace /usr/local/bin /var 2>/dev/null | head -1 | grep -q .; then
        echo "credential-looking content found"
        found=$((found + 1))
    fi
    for path in /home/agent/.pi /root/.pi; do
        if [ -e "$path" ]; then echo "agent state directory present: $path"; found=$((found + 1)); fi
    done
    if find / -name auth.json -not -path "/proc/*" -not -path "/sys/*" 2>/dev/null | head -1 | grep -q .; then
        echo "auth.json present"
        found=$((found + 1))
    fi
    exit "$found"
'

echo "== the scanner finds a planted canary (negative control)"
# The canary is a PEM header and an `auth.json`, both built at run time from ordinary words. A
# literal that looks like a token would be a false positive for every scanner that reads this file,
# and a reader who learns to ignore one credential-shaped string ignores the next real one.
control="$(docker run --rm --entrypoint bash "$image_pi" -c '
    mkdir -p /home/agent/.pi/agent
    printf -- "-----BEGIN %s PRIVATE KEY-----\n" RSA > /home/agent/.pi/agent/auth.json
    '"$scan_script"'
' 2>&1 || true)"
if [[ -n "$control" ]]; then
    pass "canary detected (${control//$'\n'/; })"
else
    fail "the scanner missed a planted canary, so its image result proves nothing"
fi

echo "== no credential material in the image"
findings="$(docker run --rm --entrypoint bash "$image_pi" -c "$scan_script" 2>&1 || true)"
if [[ -z "$findings" ]]; then
    pass "no credential, no agent state directory, no auth.json"
else
    fail "credential material present: ${findings//$'\n'/; }"
fi

echo "== the generated agent directory is 0700, its files 0600, and it is removed on exit"
# The entrypoint removes the directory before it exits, so both facts are read from one run: the
# child prints the permissions it was given, and then reports whether the path still exists.
config_probe="$(docker run --rm -e PI_API_KEY=verify-key -e PI_MODEL=verify-model \
    --entrypoint /usr/local/bin/forge-fleet-entrypoint "$image_pi" bash -c '
        set -u
        d="$PI_CODING_AGENT_DIR"
        stat -c "%a %n" "$d" "$d/models.json" "$d/settings.json"
        grep -q "verify-key" "$d/models.json" && echo "key-written-to-models-json"
        printf "%s" "$d" > /tmp/d
        exit 0
    ' 2>/dev/null)"
echo "$config_probe" | sed 's/^/    /'

if grep -qE '^700 ' <<<"$config_probe" \
    && grep -qE '^600 .*models\.json$' <<<"$config_probe" \
    && grep -qE '^600 .*settings\.json$' <<<"$config_probe"; then
    pass "directory 0700, files 0600"
else
    fail "unexpected permissions on the generated directory"
fi
if grep -q 'key-written-to-models-json' <<<"$config_probe"; then
    pass "the key reached models.json"
else
    fail "models.json does not contain the key the entrypoint was given"
fi

echo "== the generated directory is removed when the agent exits"
# The entrypoint generates its own directory, so the check cannot name it in advance. It plants a
# sentinel path, lets the entrypoint run, and asserts that every `/tmp/forge-fleet-pi-*` directory
# except the sentinel is gone — the sentinel proves the check is looking at the right parent.
cleanup_probe="$(docker run --rm -e PI_API_KEY=verify-key \
    --entrypoint bash "$image_pi" -c '
        set -u
        sentinel="$(mktemp -d /tmp/forge-fleet-pi-sentinel-XXXXXX)"
        /usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1
        leftover="$(find /tmp -maxdepth 1 -type d -name "forge-fleet-pi-*" -not -path "$sentinel" | wc -l)"
        if [ "$leftover" -eq 0 ]; then echo "cleaned=yes"; else echo "cleaned=no"; fi
        rmdir "$sentinel"
    ' 2>&1 | tail -1)"
if grep -q 'cleaned=yes' <<<"$cleanup_probe"; then
    pass "no generated directory survives the entrypoint"
else
    fail "a generated directory survived the entrypoint"
fi

echo "== the provider key is not in the agent's environment"
env_count="$(docker run --rm -e PI_API_KEY=verify-key \
    --entrypoint /usr/local/bin/forge-fleet-entrypoint "$image_pi" bash -c 'env | grep -c "^PI_API_KEY=" || true' 2>/dev/null)"
if [[ "$env_count" == "0" ]]; then
    pass "PI_API_KEY is unset for the agent command"
else
    fail "PI_API_KEY is still in the agent environment"
fi

echo "== pi is started with --no-approve"
# A PATH shim records the argument vector Pi would receive, so the assertion is on the argv the
# entrypoint builds rather than on the entrypoint's source.
argv_probe="$(docker run --rm -e PI_API_KEY=verify-key --entrypoint bash "$image_pi" -c '
    mkdir -p /tmp/shim
    printf "#!/bin/sh\nprintf \"%%s\\\\n\" \"\$@\"\n" > /tmp/shim/pi
    chmod +x /tmp/shim/pi
    PATH="/tmp/shim:$PATH" /usr/local/bin/forge-fleet-entrypoint pi --print hi
' 2>/dev/null)"
if grep -qx -- '--no-approve' <<<"$argv_probe"; then
    pass "--no-approve present; argv: $(tr '\n' ' ' <<<"$argv_probe")"
else
    fail "--no-approve missing; argv: $(tr '\n' ' ' <<<"$argv_probe")"
fi

echo "== a missing provider key fails closed"
if docker run --rm "$image_pi" pi --print hi >/dev/null 2>&1; then
    fail "the entrypoint started without PI_API_KEY"
else
    pass "refused to start without PI_API_KEY"
fi

echo "== the GitHub token reaches git and gh, and not the model provider"
# Two different credential classes: the installation token opens the repository, the provider key
# opens the model. Wiring the installation token into Pi's provider config is the confusion issue
# #95 names, so both halves are asserted.
token_probe="$(docker run --rm -e PI_API_KEY=provider-key-for-verify -e GITHUB_TOKEN=repo-token-for-verify \
    --entrypoint /usr/local/bin/forge-fleet-entrypoint "$image_pi" bash -c '
        set -u
        printf "gh_token=%s\n" "${GH_TOKEN:+set}"
        printf "git_helper=%s\n" "$(git config --get "credential.https://github.com.helper" >/dev/null 2>&1 && echo set || echo missing)"
        printf "helper_yields_token=%s\n" \
            "$(git config --get "credential.https://github.com.helper" | grep -q "password=\${GITHUB_TOKEN}" && echo yes || echo no)"
        printf "openai_key_present=%s\n" "$([ -n "${OPENAI_API_KEY:-}" ] && echo yes || echo no)"
        # Print an explicit verdict rather than a marker that only appears on failure: the
        # entrypoint echoes its own argv, so a string in this script is in the captured output too.
        if grep -q "repo-token-for-verify" "$PI_CODING_AGENT_DIR/models.json"; then
            echo "repository_token_in_models_json=yes"
        else
            echo "repository_token_in_models_json=no"
        fi
        exit 0
    ' 2>&1)"
echo "$token_probe" | sed 's/^/    /'
if grep -qx 'gh_token=set' <<<"$token_probe" \
    && grep -qx 'git_helper=set' <<<"$token_probe" \
    && grep -qx 'helper_yields_token=yes' <<<"$token_probe" \
    && grep -qx 'openai_key_present=no' <<<"$token_probe" \
    && grep -qx 'repository_token_in_models_json=no' <<<"$token_probe"; then
    pass "repository credential wired to git and gh only"
else
    fail "the repository credential is wired incorrectly"
fi

echo "== the workspace checkout is reused, not re-cloned"
# The idempotency criterion: a second start over an existing checkout must not discard the work in
# it. A file written between the two runs stands in for uncommitted work.
clone_probe="$(docker run --rm -e PI_API_KEY=verify-key --entrypoint bash "$image_pi" -c '
    set -u
    git init -q --bare --initial-branch=main /tmp/origin.git
    git clone -q /tmp/origin.git /tmp/seed
    cd /tmp/seed
    git checkout -q -b main
    echo hello > README.md
    git add README.md
    git -c user.email=t@example.com -c user.name=t commit -qm seed
    git push -q origin main
    cd /
    rm -rf /tmp/seed
    mkdir -p /tmp/ws1
    REPOSITORY_URL=/tmp/origin.git WORKSPACE_DIR=/tmp/ws1 \
        /usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1 || echo "first-run-failed"
    echo "uncommitted work" > /tmp/ws1/local.txt
    REPOSITORY_URL=/tmp/origin.git WORKSPACE_DIR=/tmp/ws1 \
        /usr/local/bin/forge-fleet-entrypoint true >/dev/null 2>&1 || echo "second-run-failed"
    [ -f /tmp/ws1/README.md ] && echo "cloned=yes"
    [ -f /tmp/ws1/local.txt ] && echo "preserved=yes"
' 2>&1)"
echo "$clone_probe" | sed 's/^/    /'
if grep -q 'cloned=yes' <<<"$clone_probe" && grep -q 'preserved=yes' <<<"$clone_probe" \
    && ! grep -q 'run-failed' <<<"$clone_probe"; then
    pass "clone happened once and uncommitted work survived the restart"
else
    fail "clone was not idempotent"
fi

echo "== the dotnet target carries the SDK"
sdk_version="$(docker run --rm --entrypoint dotnet "$image_dotnet" --version)"
if [[ -n "$sdk_version" ]]; then
    pass "dotnet --version reports ${sdk_version}"
else
    fail "dotnet is missing from the dotnet target"
fi

if [[ "$with_completion" == true ]]; then
    echo "== a real completion against PI_BASE_URL"
    if [[ -z "${PI_API_KEY:-}" || -z "${PI_BASE_URL:-}" ]]; then
        fail "--with-completion needs PI_API_KEY and PI_BASE_URL"
    else
        answer="$(docker run --rm -e PI_API_KEY -e PI_BASE_URL -e "PI_MODEL=${PI_MODEL:-gpt-oss:20b}" \
            "$image_pi" pi --print "Reply with exactly: AGENT-IMAGE-OK" 2>/dev/null || true)"
        if grep -q "AGENT-IMAGE-OK" <<<"$answer"; then
            pass "one chat completion completed"
        else
            fail "no completion: ${answer:-<empty>}"
        fi
    fi
fi

echo
if [[ "$failures" -ne 0 ]]; then
    echo "agent image verification FAILED (${failures} check(s))"
    exit 1
fi

echo "agent image verification PASSED"
