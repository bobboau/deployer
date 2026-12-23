# Deployer

Takes builds and releases from a code host and deploys them to your environments, through operations you
configure: sequences of steps such as *fetch releases → choose one → deploy to staging*, or *list what is
on staging → confirm → deploy to production*.

Sources and deployment targets are plugins. GitHub (releases, Actions builds, tags) and Azure App Service
are included; others are added without touching the rest of the application. See
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Users, roles and access tokens

Everyone signs in as a user. The first time the UI is opened on a new server it asks you to create the
first user, who is an administrator; more users and roles are then made on the *Users* page.

A **role** is a named set of permissions, and a user can do what their roles allow. The built-in
*Administrator* role allows everything. The permissions:

| Permission | Allows |
| --- | --- |
| `projects:read` / `projects:write` | see / create, change and delete projects, environments and operations |
| `hosting:read` / `hosting:write` | see / create, change and delete connections to hosting services |
| `credentials:read` / `credentials:write` | see / create, change and delete credentials (secrets are never readable) |
| `runs:read` / `runs:write` | see runs and logs / start operations and answer their prompts (this is what deploys) |
| `tokens:manage` | create and revoke your own access tokens |
| `users:manage` | manage users and roles; see and revoke anyone's tokens |
| `*` | everything |

Scripts and other programs use **access tokens** (`Authorization: Bearer dpl_…`), made on the *Access
tokens* page. A token acts as a user and can do at most what that user can; it can be limited further.

From the server's own command line, for a first user without the UI or a lost password:

```bash
dotnet run --project src/Deployer.Server -- user create --name me --password …      # an administrator
dotnet run --project src/Deployer.Server -- user password --name me --password …
dotnet run --project src/Deployer.Server -- token create --user ci --name nightly --scopes runs:read,runs:write --days 90
```

Passwords are stored only as salted hashes and tokens only as hashes. There are no rules about what a
password must contain. Nothing works without signing in, in development as well: there is no trusted
address and no bypass.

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
| `Hosting:PathBase` | (none) | Folder the application is served under behind a reverse proxy, e.g. `/deployer` |
| `Secrets:KeyDirectory` | (none) | Folder for the keys that encrypt stored credentials; without it they are kept in the database |

For a deployed environment they are environment variables (`Database__Provider=MySql`,
`ConnectionStrings__Default=…`); `deploy/install.sh` writes them for you.

## Deploying to a server

`deploy/package.sh` builds a package; `deploy/install.sh`, run as root on a Debian/Ubuntu server with
MySQL, installs or updates it as a systemd service. See [deploy/README.md](deploy/README.md).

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
scripts/add-migration.sh AddThing   # after changing the EF model: adds a migration for every engine
```
