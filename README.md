# Deployer

Takes builds and releases from a code host and deploys them to your environments, through operations you
configure: sequences of steps such as *fetch releases → choose one → deploy to staging*, or *list what is
on staging → confirm → deploy to production*.

Sources and deployment targets are plugins. GitHub (releases, Actions builds, tags) and Azure App Service
are included; others are added without touching the rest of the application. See
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Access tokens

The API, and therefore the web UI, only answers requests that carry an access token
(`Authorization: Bearer dpl_…`). Each token has scopes:

| Scope | Allows |
| --- | --- |
| `projects:read` / `projects:write` | see / change projects, environments and operations |
| `credentials:read` / `credentials:write` | list / change credentials (secrets are never readable) |
| `hosting:read` / `hosting:write` | see / change connections to hosting services |
| `runs:read` / `runs:write` | see runs and logs / start, answer and cancel runs (this is what deploys) |
| `tokens:manage` | create and revoke tokens |
| `*` | everything |

Create the first token on the server, then make more on the UI's *Access tokens* page:

```bash
dotnet run --project src/Deployer.Server -- token create --name me                  # all scopes
dotnet run --project src/Deployer.Server -- token create --name ci --scopes runs:read,runs:write --days 90
```

Only a hash of each token is stored, and a token can never grant more than its creator holds. In
Development, `Access:TrustLocalhost` is on: requests from the same machine need no token. Leave it off when
deployed. The API contract is at `/api/openapi.json`.

## Run locally

Requires the .NET 10 SDK.

```bash
dotnet run --project src/Deployer.Server
```

Open http://localhost:5276. A SQLite database (`deployer.db`) is created and migrated on first start.

## Configuration

| Setting | Default | Meaning |
| --- | --- | --- |
| `Database:Provider` | `Sqlite` | `Sqlite` or `MySql` |
| `ConnectionStrings:Default` | `Data Source=deployer.db` | Connection string for that engine |
| `Database:MigrateOnStartup` | `true` | Apply pending migrations when the server starts |
| `Access:TrustLocalhost` | `false` (`true` in Development) | Give tokenless requests from the same machine every scope |

For a deployed environment, set them as environment variables:

```bash
Database__Provider=MySql
ConnectionStrings__Default="Server=…;Database=deployer;Uid=…;Pwd=…"
```

## Authenticating to GitHub and Azure

Credentials are created in the UI (Credentials page, or in place while configuring a project) and stored
encrypted.

- **GitHub**: public repositories work with no credential, within GitHub's anonymous limit of 60 API
  requests an hour. Downloading *Actions build artifacts* always needs a token, even for public
  repositories (release assets do not). Use a fine-grained token with read access to Contents, Actions and
  Metadata.
- **Azure**: set up once as a *hosting connection* (Hosting page): the subscription and the credential.
  Each environment then only names the resource group, app and slot. The credential is either a *service principal* (tenant ID, client ID, client secret), or *the identity of this
  server* (its managed identity when hosted in Azure, your `az login` locally). Either needs a role on the
  target app that allows deployment, such as Website Contributor.

## Development

```bash
dotnet test                         # unit, engine and architecture tests
scripts/reset-migrations.sh         # after changing the EF model, while nothing is deployed yet: rebuilds
                                    # the single Initial migration for every engine and wipes the local db
scripts/add-migration.sh AddThing   # once a real database exists: adds a migration for every engine
```
