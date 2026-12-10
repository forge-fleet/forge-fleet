# Drive Pi from the sidecar over the Pod loopback

The recipe that proves [issue #124](https://github.com/forge-fleet/forge-fleet/issues/124) end to end: two
containers in one network namespace, where a Supervisor-shaped client reaches Pi through the bridge in the
agent container at `127.0.0.1` — the shape the Worker's Job template will use
([ADR-0045](../../docs/adr/0045-lease-owner-and-supervisor-transport.md)).

This is **not** the platform Job. Attempt namespaces come from the Worker's fixed template
([ADR-0028](../../docs/adr/0028-worker-workspace-reconciler.md)); this is a hand-run recipe, in `examples/`
for [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach).

| File        | Purpose                                                                                                           |
| ----------- | ----------------------------------------------------------------------------------------------------------------- |
| `probe.mjs` | A Supervisor-shaped client: connects to the bridge, sends the start frame, and speaks JSONL.                      |
| `start.sh`  | Builds the agent image, starts the bridge, runs the probe from a second container, and runs the negative control. |

## Why Docker and not a Pod

Two containers in one Pod share a network namespace. Docker reproduces that exactly with
`--network container:<name>`, and a local image is then usable without a registry — which a
`docker-desktop` cluster does not offer. So the check stays a one-command loop, and the reachability
assertion is real rather than a mock:

```bash
./examples/pod-loopback/start.sh            # build, run, probe, negative control
./examples/pod-loopback/start.sh build      # build the agent image from this tree
./examples/pod-loopback/start.sh probe      # probe a bridge that is already running
./examples/pod-loopback/start.sh negative   # a container outside the namespace cannot reach it
./examples/pod-loopback/start.sh logs       # the bridge's log
./examples/pod-loopback/start.sh delete     # remove the container
```

`make pod-loopback-check` runs the same script.

`pod.yaml` is the Kubernetes shape of the same two containers. A `docker-desktop` cluster does not see locally
built images, so it is validated rather than applied: `./examples/pod-loopback/start.sh check` runs a client-side
dry run. On a cluster whose kubelet shares this Docker's image store — Docker Desktop's own with
`imagePullPolicy: Never`, or a kind/k3d load — `kubectl apply -f pod.yaml` runs the identical pair.

## What the probe proves

1. **The bridge accepts a start frame and answers it**, correlated by the `id` the adapter sends.
2. **Pi is a child of the bridge**, not of the probe: the real `pi` in the image answers the `get_state`
   handshake and the probe reads its reply over the socket unchanged.
3. **Closing the connection ends Pi** — the bridge reaps the process group it leads, which `logs` and the
   next session both show.
4. **The listener is bound to `127.0.0.1`, not a wildcard address.** The probe asserts the address the
   bridge reports, and the negative control starts a container with its own network namespace and
   requires `ECONNREFUSED`.

## The shared volume

The Supervisor writes the attempt's `models.json` and steer key; Pi reads them from the other container. Both
mount one emptyDir at `/var/run/forge-fleet/agent`, and the Supervisor is configured with
`SharedVolumePath` and `AgentDirectoryPath` pointing at it, so the start frame names a path Pi can open rather than
the Supervisor's own `/tmp`. The Docker recipe mirrors this: a host directory is bind-mounted at that path, so the
probe proves the same file is reachable under the path the frame carries.

## What it does not prove

- **Nothing in the Pod talks to the Control Plane.** This recipe starts no Worker, so the Supervisor's
  assigned mode and the Worker's control surface are the sibling slices, not this one.
- **No model call.** The probe sends a `get_state` handshake and never prompts. A real completion needs a
  provider, which the opt-in `scripts/m0/verify-agent-image.sh --with-completion` already covers.
- **The .NET Supervisor host is not driven here.** `PiRpcAgentRuntimeBridgeTests` is what proves the
  adapter talks to the bridge; it re-runs the whole protocol suite, unchanged, over this transport
  (ADR-0045).
