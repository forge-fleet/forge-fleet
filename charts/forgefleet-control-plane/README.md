# charts/forgefleet-control-plane

The Control Plane API and the console SPA it serves: **one image, one origin**.

|            |                                                                                                                                            |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status** | Chart — renders; not deployed to a cluster yet                                                                                             |
| **Spec**   | [§12.3](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.10](../../SPEC.md#1610-telegram-and-ui) · [ADR-0003](../../docs/adr/0003-development-jwt-authentication.md) |
| **Code**   | [Control Plane](../../src/ForgeFleet.ControlPlane) · [console](../../src/ForgeFleet.Console) · [image](../../images/control-plane/Dockerfile) |

```bash
kubectl create namespace forgefleet
helm install forgefleet-control-plane charts/forgefleet-control-plane \
  --set existingSecret=forgefleet-control-plane
```

This is a **Development install**. The login endpoint signs with the Development issuer and answers
`503` outside Development (ADR-0003), so the chart sets `ASPNETCORE_ENVIRONMENT=Development`; a
production identity issuer is a later decision. The chart defaults to the `forgefleet` namespace, not
the foundation chart's `platform` namespace, which is default-deny. Admitting an operator or an ingress
controller is the peer policy's job; this chart does not own another chart's allow rules.

## Why the console is here

The alternative was a separate static host. It would need a second deployment, a second URL, and a
CORS policy that trusts the API origin, while buying nothing in this milestone. The
[image](../../images/control-plane/Dockerfile) builds Vite's `dist/` into `wwwroot`, so the page and
the API share an origin and the same bearer token reaches `GET /v1/projects/{id}/tasks`. Vite's dev
server remains the local workflow; see the [console README](../../src/ForgeFleet.Console) and
[dev-setup](../../docs/dev-setup.md#operator-console).

The SPA stores the token in memory only. It does not derive authorization: the API's authorization
policy and project-ownership check decide every read.

## The Secret

`existingSecret` is required. It is read with `envFrom`, so it carries the non-secret configuration
and the credentials together in ASP.NET Core's `__` form:

| Key | Why |
| --- | --- |
| `ConnectionStrings__ControlPlane` | PostgreSQL connection string |
| `Authentication__Schemes__Bearer__SigningKeys__0__Issuer` | The Development issuer, today `dotnet-user-jwts` |
| `Authentication__Schemes__Bearer__SigningKeys__0__Value` | The base64 HS256 key `dotnet user-jwts` owns |
| `ControlPlane__Auth__Credentials__0__Username` | A configured console operator |
| `ControlPlane__Auth__Credentials__0__Password` | That operator's password |
| `ControlPlane__Auth__Credentials__0__ActorId` | The `sub` the minted token carries |
| `ControlPlane__Auth__Credentials__0__ProjectId` | The `project` claim the API then proves ownership of |
| `ControlPlane__Auth__Credentials__0__Capabilities__0` | A capability the token carries; repeat with `__1`, `__2`, … |

No password or signing key belongs in `values.yaml`. Startup validation refuses `auth.enabled=true`
with no credentials or no single signing key, rather than accepting every caller.
