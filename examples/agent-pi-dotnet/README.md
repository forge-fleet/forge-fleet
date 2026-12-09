# Run the agent image in a Pod

A recipe for driving the published `agent-pi-dotnet` image inside Kubernetes, for the things a
`docker run` cannot check: the Pod security context, the non-root uid, a mounted workspace, and
reaching a model provider from inside a container network.

This is **not** part of the platform. Attempt namespaces are created by the Worker from a fixed
template ([ADR-0028](../../docs/adr/0028-worker-workspace-reconciler.md)), so a Pod in the chart
would make every attempt a Git change. `examples/` is the place [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach)
reserves for a runnable recipe.

| File | Purpose |
| --- | --- |
| `pod.yaml` | The Pod. `args` is the container command. |
| `start.sh` | Applies it and enters a mode; supports multiple instances. |

## Prerequisites

```bash
kubectl config get-contexts                      # a cluster with a node Ready
curl -s http://localhost:11434/api/tags >/dev/null && echo ollama ok
```

`pod.yaml` defaults to the `docker-desktop` context and to Ollama on the host. Both are one
place in the file; change them for your machine.

The image is private, so either log in where the cluster can see it, or create a pull secret and
reference it with `imagePullSecrets`. Docker Desktop reuses your `docker login`; a Lima/K3s
cluster does not.

`pod.yaml` names the image by **digest**, not by tag, so the example reproduces the same image
tomorrow. To move it forward:

```bash
docker buildx imagetools inspect ghcr.io/forge-fleet/forge-fleet/agent-pi-dotnet:latest | grep Digest
# then replace the pin in pod.yaml — the index digest, not a per-architecture one
```

## Credentials — two Secrets, both from your own config

`pod.yaml` carries no personal data. It references two Secrets, both `optional: true` so the
example still starts before they exist:

```yaml
      envFrom:
        - secretRef: { name: agent-git, optional: true }     # GIT_AUTHOR_NAME, GIT_AUTHOR_EMAIL
        - secretRef: { name: agent-github, optional: true }  # GITHUB_TOKEN
```

Create them straight from what you already have, so nothing is retyped and nothing lands in a file:

```bash
# Commit identity, from your global git config.
kubectl --context docker-desktop create secret generic agent-git \
  --from-env-file=<(printf 'GIT_AUTHOR_NAME=%s\nGIT_AUTHOR_EMAIL=%s\n' \
      "$(git config --global user.name)" "$(git config --global user.email)")

# Repository access, from the token gh already holds.
kubectl --context docker-desktop create secret generic agent-github \
  --from-env-file=<(printf 'GITHUB_TOKEN=%s\n' "$(gh auth token)")
```

`--from-env-file`, never `--from-file` or `--from-literal`: a file adds a trailing newline to the
token and `gh` then reports an authentication failure that looks like a bad token.

Without the identity, the container still starts and the entrypoint logs:

```
[entrypoint] GIT_AUTHOR_NAME/GIT_AUTHOR_EMAIL are not set; git will refuse to commit until they are
```

`git commit` then fails with *"Please tell me who you are"* — at the first commit, not at startup.
Without `GITHUB_TOKEN`, `git` and `gh` reach only public repositories.

Both are read from the environment by the entrypoint, which sets `git config --global user.name`
and `user.email` and wires the token into a git credential helper. The token deliberately stays in
the agent's environment, so a command the model runs can read it — an installation token scoped to
one repository in the platform, your own token here.

## Modes

```bash
./start.sh chat     # idle pod, then Pi's TUI — ready to type
./start.sh once     # one-shot run: print the logs, then delete the Pod (KEEP=1 to inspect)
./start.sh          # idle pod, then a prepared shell (kubectl exec)
./start.sh rpc      # idle pod, then Pi RPC on stdin
./start.sh list     # the pods this example owns, with their phase
./start.sh delete [all]
CONTEXT=microk8s ./start.sh
```

`once` deletes its Pod after printing the logs. A bare Pod has **no garbage collector** — unlike a
`Job`, it keeps its terminal `Completed` phase forever — so without this every smoke test would
leave a row behind. `KEEP=1 ./start.sh once` keeps it so the filesystem can be inspected.

Every mode restores the environment the entrypoint exported: `PI_CODING_AGENT_DIR` so `pi` finds
its models, and `GH_TOKEN` plus the git credential helper so `gh` and `git push` work. `kubectl
exec` starts a new process from the pod spec and inherits none of it — which is why a bare
`kubectl exec … -- pi` reports no models and a push asks for a username.

## Several agents at once

`chat`, `debug`, and `rpc` **allocate a new Pod each time they run**. The id is the next free
number, so three terminals get three Pods without any flag:

```bash
./start.sh chat     # terminal 1 -> agent-pi-dotnet-1
./start.sh chat     # terminal 2 -> agent-pi-dotnet-2
./start.sh list
agent-pi-dotnet-1   Running
agent-pi-dotnet-2   Running
```

Set `INSTANCE` to reuse a specific one, which is how a session is resumed after a terminal closes:

```bash
INSTANCE=2 ./start.sh chat
```

Sharing a Pod was the earlier behaviour and it was wrong: one container means one `/workspace`, one
Pi session directory, and one clone — three terminals became three `pi` processes editing the same
checkout. Each Pod now has its own `emptyDir` workspace, its own session directory, and its own
entrypoint, and they all read the same Secrets.

`delete` refuses to guess when several instances exist:

```console
$ ./start.sh delete
which one? pass INSTANCE=<id> or 'delete all'.
agent-pi-dotnet-1   Running
agent-pi-dotnet-2   Running
```

`./start.sh delete all` removes every instance and both Secrets. Pods are selected by the
`app.kubernetes.io/name` label, so it cannot touch anything this example did not create.

## Interactive login (local only)

`pod.yaml` sets `AGENT_ALLOW_INTERACTIVE_AUTH=1`. Without it the image fails closed by design
(SPEC §19 LC-09): `git push` returns *"could not read Username"* and `gh` says *"not logged into any
GitHub hosts"* instead of waiting for a human. With it, both prompt — `gh` prints a device code you
approve — which is what a debugging session wants and an unattended run must not have.

Remove the variable to see the refusal. Two limits: the prompt needs a TTY (`chat` has one; `once`,
`rpc`, and anything piped do not), and the login lives only in the container's
`~/.config/gh/hosts.yml`, so it disappears with the pod.

`chat`, `debug`, and `rpc` **reuse a pod that is already running** and only replace one that is
`Completed`, `Error`, or absent. That matters: deleting a pod an interactive `kubectl exec` is
attached to sends SIGTERM then SIGKILL, and the attached shell exits `137`, which looks like an
out-of-memory kill but is not.

`chat` is the one for interactive work: it sets `PI_CODING_AGENT_DIR` and a usable `TERM`, then
`exec`s `pi`, so the TUI starts with the model already selected. Extra arguments go to `pi`:

```bash
./start.sh chat --model forge-fleet/deepseek-v4.1-flash:cloud
./start.sh chat --list-models
```

`once` output:

```
[entrypoint] git identity set to Your Name <you@example.com>   # from the agent-git Secret
[entrypoint] gh authenticated from GITHUB_TOKEN
uid=10001(agent)  11.0.101  ONCE-OK
```

## Why `pi` reports "No models available" in a plain shell

`kubectl exec` starts a process from the **pod spec**, not from the entrypoint's process. The
entrypoint generates Pi's config into a `0700` temp directory and exports `PI_CODING_AGENT_DIR`;
that export is invisible to `exec`. `start.sh` finds the directory and sets the variable back:

```console
$ ./start.sh
PI_CODING_AGENT_DIR=/tmp/forge-fleet-pi-a7UdOo
try: pi --print "Reply only: OK"
agent@agent-pi-dotnet:/workspace$ pi --print "Reply only: OK"
OK
```

A bare `kubectl exec … -- pi` still fails, because it does not run that preamble. The same
preamble restores `GH_TOKEN` and the git credential helper, so `gh` and `git push` work from the
shell too.

`chat` also replaces `TERM=dumb`, which `kubectl` sets when it has no local terminal to copy
from. Pi's full-screen TUI cannot render under it.

## Why one manifest and not two

`args` is the only line that differs between "idle so I can exec" (`sleep infinity`) and "run once
and print". A second file would duplicate the whole manifest for one line, so `start.sh once`
renders the command into a temp file instead. A Pod cannot be patched after creation —
`spec.containers[*].args` is immutable — which is why the render happens before `apply`.

## What this does not prove

- **Not the platform topology.** In the real cluster an agent reaches models only through the LLM
  Gateway ([docs/egress-profiles.md](../../docs/egress-profiles.md)); this talks to the host
  because the Gateway does not front the agent yet (#42, #88).
- **Not a Forge Fleet run.** No Supervisor in the image yet, so no lease, no Control Plane client,
  no run state. Steering works at Pi's RPC level only; the Control Plane path is #94.
- **Not the Lima cluster as written.** There `host.docker.internal` does not exist (use the VM's
  host gateway) and the private image needs an `imagePullSecrets` entry.
- **Not amd64.** Verified on arm64 only.

## Cleanup

```bash
./start.sh delete all
kubectl --context docker-desktop get pods,secret
```

A `Completed` Pod that is not deleted is normal but permanent: `restartPolicy: Never` plus no
controller means nothing reaps it. Use `list` to find them.
