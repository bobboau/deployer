# Architecture and design intentions

This document records *why* the code is shaped the way it is, so that later work extends the design instead
of short-circuiting it. If a change seems to require breaking something written here, the change is
probably in the wrong place.

## What the application is

Deployer moves builds and releases from **sources** (code hosts) to **environments** (deployment targets).
It does not have a fixed workflow. A project owner composes **operations** out of **steps**, and running
operations is what users do day to day.

So there are exactly three things that vary, and each is a plugin point:

| Varies | Interface (`Deployer.Abstractions`) | Shipped today | Expected later |
| --- | --- | --- | --- |
| Where builds/releases come from | `ISourceProvider` | GitHub | GitLab, Bitbucket, Azure DevOps… |
| Which hosting service, and how it is reached | `IHostingProvider` | Azure (a subscription) | AWS, on-premises, … |
| What is deployed to inside it | `IDeploymentProvider` (a target type) | Azure App Service | other Azure services, … |
| How we sign in to either | `ICredentialType` | GitHub token; Azure service principal; Azure ambient identity | GitHub App, AWS keys, … |
| What an operation can do | `IOperationStep` | 8 built-in steps | anything |

**GitHub and Azure are the first implementations, not the design.** Everything outside
`src/Deployer.Providers.*` is written as if it had never heard of them.

## Projects and the dependency rule

```
Deployer.Shared          DTOs + descriptors. The only project the Blazor client references.
Deployer.Abstractions    Plugin contracts and the provider-neutral model (SourceItem, …).   → Shared
Deployer.Data            Entities + DeployerDbContext (engine-neutral).                     → Shared
Deployer.Data.Sqlite     SQLite registration + migrations.                                  → Data
Deployer.Data.MySql      MySQL registration + migrations.                                   → Data
Deployer.Core            Registry, credential store, project service, operation engine,
                         built-in steps.                                                    → Abstractions, Data
Deployer.Providers.*     One project per code host / cloud.                                 → Abstractions ONLY
Deployer.Server          ASP.NET Core host: MVC API controllers, serves the client.         → everything
Deployer.Client          Blazor WebAssembly UI.                                             → Shared ONLY
```

- Provider projects depend only on `Deployer.Abstractions`. They cannot see the database, the engine or
  each other.
- Nothing depends on a provider project except `Deployer.Server`, and inside the server only
  `ProviderModules.cs` may use provider types. That file is the composition root.
- `tests/Deployer.Tests/ArchitectureTests.cs` enforces all of this, including a scan that fails if the
  words github, azure, aws, etc. appear in provider-neutral source. **If that test fails, move the code
  into a provider; do not edit the test's exclusions.**

## How provider-neutrality is achieved

### Descriptors drive the UI and the storage

A provider, credential type or step type describes its settings as a list of `FieldDescriptor`
(key, label, kind, required, help, default). From that one list:

- the server validates and stores the settings as a JSON string dictionary (`*ConfigJson` columns), so
  **adding a provider never needs a schema change**;
- `GET /api/catalog` publishes the descriptors;
- the client's `ConfigForm.razor` renders the form.

Consequently the client contains no provider-specific markup and must not gain any. If a provider needs a
kind of input that does not exist, add a `FieldKind` and teach `ConfigForm` to render it for everyone.

### Fields offer live choices wherever the provider can list them

Nobody should hunt down an identifier and paste it when a working connection can list the options.

- A `FieldDescriptor` with `Lookup = true` gets its choices from the owning provider's `LookupAsync`
  (source provider, hosting provider, target type, or step type). `DependsOn` names the fields that must
  be filled in first (app depends on resource group; repository depends on owner).
- The request carries the form's *current, unsaved* values plus what the lookup runs against (credential,
  hosting connection, or the project's source), so choices work while a thing is still being created.
  Endpoints: `POST /api/lookups/{source|hosting|target|step}`; logic in `LookupService`.
- Every choice is a `FieldOption(Value, Label, Description)`. **Label is the name a person recognises;
  the stored identifier, if different, goes in Description.** When the stored value is opaque (a GUID),
  `StoreLabelAs` saves the label in a `Hidden` field so lists can show the name without another call.
- A lookup that fails (no credential, no permission, dependency missing) returns `ok: false` and a
  reason. The UI shows the reason and lets the user type the value. Lookups assist; they never block.
- The client has one control for this, `Combo.razor`: type to filter, pick with mouse or keyboard, shows
  label with the stored value underneath. `ConfigForm` uses it for every lookup field and the run view
  uses it for selection prompts. New pick-from-a-list UI uses `Combo` too.
- Choices load when a box is first opened, not when a page loads, so opening a form costs no provider
  calls (this matters for anonymous rate limits).

Today: source owner (with a credential), repository, build workflow; hosting subscription; target
resource group, app, slot; the branch filter of the builds step. **When writing a provider, make every
field a lookup whose values the service can enumerate.**

### One model for "things that can be deployed"

Releases, builds and tags from any source are all `SourceItem` (kind, id, label, version, commit, branch,
status, artifacts, plus a free `Properties` bag for provider extras). Steps that select, gate and deploy
work on `SourceItem` and therefore on anything any provider returns. Do not add provider-specific item
types; put extras in `Properties`.

"Builds of a release" is not a special feature: a release item carries a `commitSha`, and the builds step
accepts a commit filter (`${release.commitSha}`).

### Sources and targets never meet

`DeploymentAccess` (Core) downloads the chosen artifact from the source provider to a temp file and hands
the file path to the deployment provider. A deployment provider never knows where a package came from and
a source provider never knows where it goes. Any source works with any target.

### Hosting connections are separate from environments

Deploying somewhere needs two different kinds of information, with different owners and lifetimes:

| | Hosting connection | Environment |
| --- | --- | --- |
| Is | a connection to a hosting service | the mapping of one project onto a connection |
| Belongs to | nobody; shared | one project |
| Holds | provider, account-level settings, credential | connection id, target type, target settings |
| Example (Azure) | subscription ID + service principal | App Service: resource group, app name, slot |
| Described by | `IHostingProvider.Descriptor.Fields` | `IDeploymentProvider.Descriptor.Fields` |

So two environments in the same subscription share one connection and repeat nothing, and rotating a
credential or moving subscription is one edit. A target type names the hosting provider it belongs to
(`TargetTypeDescriptor.HostingProviderKey`); an environment may only use target types of its connection's
provider. At deploy time the provider receives a `DeploymentContext`: the connection (settings +
decrypted credential) and the environment's target settings.

When adding a setting, ask: would two environments in the same account type the same value? Then it is a
connection field. Environments must never carry credentials or account identifiers.

(The source side is not split this way yet: a project holds its source settings and points at a
credential directly. If several projects come to share more than a credential, e.g. an enterprise server
address, give sources the same connection/mapping split rather than duplicating settings.)

### Credentials are separate, typed and shared

A credential is its own record with a *type* (`ICredentialType`). A source or hosting provider declares which credential
type keys it accepts and whether it allows anonymous access. This lets several providers share one
credential type (every future Azure deployment provider uses the two Azure types via
`AzureAuthentication`) and lets one provider accept several ways of signing in.

## Operations

An operation is an ordered list of steps: `{ name, typeKey, config }`. That is the entire definition; it is
stored as JSON on the `Operation` row.

- Each step's result is stored under the step's **name**. Later steps reference it in their config with
  `${name}` or a path like `${name.commitSha}` / `${name.artifacts.0.name}` (`Engine/Expressions.cs`).
  A value that is exactly one reference yields the JSON value itself (so a list can be passed to a
  selection step); otherwise references are interpolated into text.
- Expressions are deliberately *not* a language: no conditions, functions or arithmetic. **If an operation
  needs logic, write a step type.**
- A step that needs the user returns `StepResult.AwaitInput` describing the prompt (select / confirm /
  text). The engine persists the run as `WaitingForInput` and stops. When the user answers, the same step
  is executed again with `IStepContext.Input` set. This is how "a dropdown populated with builds and a
  button" exists without the engine or the UI knowing what a build is.

### Built-in step types (`Deployer.Core/Steps`)

| Key | Does |
| --- | --- |
| `source.list-releases` / `source.list-builds` / `source.list-tags` | Fetch items from the project's source |
| `input.select` | Pause; user picks one item of a list |
| `input.confirm` | Pause; user confirms (cancel the run to decline) |
| `deploy.artifact` | Download an item's artifact and deploy it to an environment |
| `deploy.require-deployed` | Fail unless the item was already deployed successfully to an environment |
| `deploy.list-deployed` | List the items successfully deployed to an environment |

"Environment B only after environment A" is composition, not a feature: put `deploy.require-deployed (A)`
before `deploy.artifact (B)`, or populate B's dropdown from `deploy.list-deployed (A)`.

Built-in steps are written against `Deployer.Abstractions` only (`IStepContext`), exactly as a step shipped
by a provider module would be. Keep them that way.

### The engine

- `RunService` creates runs and accepts answers; `RunQueue` wakes `RunWorker`; `RunExecutor` runs steps
  until the run ends or pauses.
- All run state is in the `OperationRun` row (definition snapshot, variables, current step, pending
  input). A paused run holds no memory or thread and survives restarts. Runs that were *executing* at a
  restart are marked failed.
- A run snapshots the operation's steps at start, so editing an operation never changes a run in flight.
- `DeploymentRecord` is the history that gating and the "what is deployed where" cards read. An item's
  identity is `(Kind, Id)`.
- `EnvironmentLocks` allows one deployment at a time per environment.
- `RunExecutor` must never special-case a step type. Everything it needs comes through `StepResult`.

## Database

- One `DeployerDbContext` for all engines; choose with `Database:Provider`. SQLite for local development,
  MySQL when deployed (`MySql.EntityFrameworkCore`, Oracle's provider — Pomelo had no EF Core 10 release
  when this was written).
- Migrations are per engine, in `Deployer.Data.Sqlite` and `Deployer.Data.MySql`. Each has a design-time
  factory, so migrations are generated without a running database. Always change both together.
- **Pre-release rule:** until the application is first deployed there is exactly one migration, `Initial`,
  and it is regenerated (with the local database wiped) on every model change:
  `scripts/reset-migrations.sh`. From the first deployment on, that script is retired and changes are
  additive: `scripts/add-migration.sh Name`.
- Portability rules for the model: no `HasColumnType`, no raw SQL, no engine functions; `DateTime` (UTC)
  instead of `DateTimeOffset` (SQLite cannot sort it); max length on every indexed string (MySQL
  requires it); enums stored as strings; keys are client- or app-assigned GUIDs (`ValueGeneratedNever`).
- Supporting another engine = a new `Deployer.Data.X` project plus one case in `Server/Database.cs`.

## Secrets

- Secret fields (`FieldKind.Secret`) exist only on credential types. They are encrypted with ASP.NET Core
  Data Protection before being stored, are write-only through the API (a blank value on save keeps the
  stored one), and are decrypted only to build the `ProviderContext` for a provider call.
- Data Protection keys are stored in the application database so that any hosting works out of the box.
  That means the keys sit beside the ciphertext. **For production, protect the key ring** (for example
  `ProtectKeysWith…` a certificate or a cloud key vault) in `Program.cs`.

## Access: tokens and scopes

- The API has one way in: an access token in `Authorization: Bearer`, checked by
  `Server/Auth/ApiAuthentication.cs`. Tokens are random secrets stored only as SHA-256 hashes
  (`ApiTokenService`), with scopes, optional expiry and revocation.
- Every action declares the single scope it needs with `[RequireScope]`. Scopes are defined once, in
  `Deployer.Shared/Access.cs`, with their descriptions; the UI and `GET /api/me` list them from there.
  Areas: projects, hosting, credentials, runs, tokens. Reads and writes are separate scopes per area, and `runs:write` is the one that can cause a deployment.
- A token can only create tokens with scopes it holds itself.
- **The web UI is just another API client.** It stores a token in the browser and has that token's scopes.
  There is no cookie session, no UI-only endpoint and no bypass, so anything a person can do in the UI a
  script or agent with the same scopes can do through the API, and nothing more.
- `Access:TrustLocalhost` (Development only) treats tokenless loopback requests as holding `*`. It is
  ignored when forwarding headers are present, and must stay off in deployment.
- The first token is created out of band: `Deployer.Server token create --name …`.
- Runs record the name of the token that started them (`StartedBy`).
- `/api/openapi.json` describes the API. `.claude/skills/deployer` is the agent-facing guide to it; keep
  it in step with the controllers.

## How to extend

**A new code host** — create `src/Deployer.Providers.X` (references `Deployer.Abstractions`), implement
`ISourceProvider` and any `ICredentialType`s, expose `AddXProvider(this IServiceCollection)`, add the
project reference and one line in `Server/ProviderModules.cs`. No other file changes.

**A new hosting service** — same, implementing `IHostingProvider` (what one connection needs) and at least
one `IDeploymentProvider` target type naming it in `HostingProviderKey`.

**Another thing to deploy to in a hosting service that is already present** — one more
`IDeploymentProvider` in that provider's project. It reuses the existing connections and credentials, and
declares only its per-environment fields.

**A new thing operations can do** — implement `IOperationStep`, register it (`CoreServices.cs` for
provider-neutral steps, or the provider's module). It appears in the step picker automatically.

**A new way to sign in** — a new `ICredentialType`, added to the provider's `CredentialTypeKeys`, handled
where that provider builds its requests.

## Known gaps

- No user accounts or single sign-on: access is by scoped tokens only, and a token is not tied to a person.
- Scopes are application-wide; a token cannot be limited to one project or environment.
- Single server process only: the run queue, cancellation and environment locks are in memory.
- A project has exactly one source.
- The Azure provider targets the public Azure cloud (management endpoint is a constant in the provider).
- GitHub sign-in is by token only; a GitHub App credential type is the natural next one.
- Run logs are polled once a second, not pushed.
