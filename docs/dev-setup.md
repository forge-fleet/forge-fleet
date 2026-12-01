# Local development setup

## Prerequisites

- .NET SDK 11.0.100 or later feature band (`global.json` pins the floor and rolls
  forward within the feature band).
- Docker, for PostgreSQL 18 and the integration tests.

K3s is not required for the current skeleton.

## Database

The Control Plane persists runs and commands in PostgreSQL ([SPEC §10](../SPEC.md#10-data-model)).
Start it with compose:

```bash
docker compose up -d
```

That runs `postgres:18-alpine` on **port 54318** (not 5432, to avoid colliding with a
Postgres already on your machine). The Control Plane reads
`ConnectionStrings:ControlPlane` from the ignored
`src/ForgeFleet.ControlPlane/appsettings.local.json`. Create that file with your local
connection string:

```json
{
  "ConnectionStrings": {
    "ControlPlane": "SET_YOUR_CONNECTION_STRING"
  }
}
```

The committed [appsettings.Development.json](../src/ForgeFleet.ControlPlane/appsettings.Development.json)
keeps this setting empty. Run the host from its project directory so the local file is loaded:

```bash
cd src/ForgeFleet.ControlPlane
dotnet run
```

The host applies EF Core migrations at startup and does not seed sample runs. Run creation is
not implemented yet.

Development command requests use bearer JWTs. From the project directory, create a local token:

```bash
dotnet user-jwts create --name local-operator --audience forgefleet-control-plane --valid-for 1h
```

The tool stores the signing key in .NET user-secrets and prints the token. Send it as
`Authorization: Bearer <token>`. Outside Development, no authentication scheme is configured,
so command requests fail closed with `401` until a production issuer is selected. See the
[dotnet user-jwts documentation](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/jwt-authn?view=aspnetcore-10.0).

Migrations live in
[src/ForgeFleet.ControlPlane/Persistence/Migrations](../src/ForgeFleet.ControlPlane/Persistence/Migrations).
After changing the model:

```bash
dotnet ef migrations add <Name> --project src/ForgeFleet.ControlPlane   --output-dir Persistence/Migrations
```

## Build and test

```bash
dotnet build ForgeFleet.sln -warnaserror
dotnet test ForgeFleet.sln
```

The integration tests use Testcontainers and start their own PostgreSQL, so they do not
need `docker compose up`. They do need a running Docker daemon.

Build output goes to `artifacts/` (`Directory.Build.props`), which is gitignored.

## Secrets

Real credentials never enter the repository. `.gitignore` blocks `appsettings.local.json`
and `appsettings.<Environment>.local.json` in every project.

**Use `appsettings.local.json` in the project that needs the setting.** Each project gets
its own file with only the keys that project uses; there is no shared secret file to keep
in sync.

```bash
cp src/ForgeFleet.LlmGateway/appsettings.local.json.example \
   src/ForgeFleet.LlmGateway/appsettings.local.json
# then edit it
```

The file is loaded **only** when `ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT` is
`Development`, so it cannot silently take effect in a deployed environment.

> **The working directory must be the project directory.** Configuration uses a relative
> file name, resolved against the current directory. The editor launch profiles
> (`.vscode/launch.json`) set this correctly. Running the built DLL by hand from the
> repository root loads no configuration at all, and the process starts with empty
> settings rather than failing loudly.

`appsettings.local.json` is intended for local keys. If you prefer to keep secrets out of
the working tree entirely, user-secrets work too and are also environment-scoped:

```bash
dotnet user-secrets --project src/ForgeFleet.LlmGateway set LlmGateway:Provider:ApiKey "<key>"
```

Verify nothing accidental is staged before committing:

```bash
git status --short
git diff --cached --name-only | grep -E 'appsettings\..*local' && echo 'STOP: secret staged'
```

## Provider

The LLM Gateway is designed against an OpenAI-compatible wire API (SPEC §15). The
reference provider in configuration is Ollama. Set `LlmGateway:Provider:BaseUrl` and
`DefaultModel` in `src/ForgeFleet.LlmGateway/appsettings.json`; the key comes from one of the two
options above.

The upstream key is never exposed to an agent. Agents will receive an opaque,
attempt-scoped token instead (SPEC LLM-01); that path is not implemented yet.

## Documentation

- [AGENTS.md](../AGENTS.md) — rules and current state of the codebase
- [ADR index](adr/README.md) — architectural decisions, starting with
  [ADR-0001](adr/0001-dotnet-modular-monolith.md) on the project layout
- [SPEC.md](../SPEC.md) — the requirements this repository implements

When editing a document, check by hand that every relative link resolves from that file's
directory and every `#anchor` matches its target heading. The anchor format is described in
[AGENTS.md](../AGENTS.md#anchor-format).
