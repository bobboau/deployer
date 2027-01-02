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
| What an operation can do | `IOperationStep` | the built-in steps below | anything |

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

Releases, builds, tags and merged changes (pull or merge requests) from any source are all `SourceItem` (kind, id, label, version, commit, branch,
status, artifacts, plus a free `Properties` bag for provider extras). Steps that select, gate and deploy
work on `SourceItem` and therefore on anything any provider returns. Do not add provider-specific item
types; put extras in `Properties`.

An item without a file of its own (a tag, a merged change) offers the code of its commit as an archive, so
a project that is installed from its source deploys the same way as one with built packages.

"Builds of a release" is not a special feature: a release item carries a `commitSha`, and the builds step
accepts a commit filter (`${release.commitSha}`).

### Sources and targets never meet

`DeploymentAccess` (Core) downloads the chosen artifact from the source provider to a temp file and hands
the file path to the deployment provider. A deployment provider never knows where a package came from and
a source provider never knows where it goes. Any source works with any target.

### Installing on the server itself: hand-off folders

`Deployer.Providers.HandOff` deploys to the machine Deployer runs on without Deployer holding any rights
there (its service is sandboxed and cannot become another user). A hand-off folder is `incoming/` and
`done/` under `/var/lib/deployer-handoff/<name>/`: the provider writes the package and a request (id,
checksum, what it is) into `incoming`, and waits for `done/<id>.json` (`ok`, `message`, `log`). The other
side is `deploy/handoff/deployer-handoff-receive`, started as root by a systemd path unit. It unpacks as
the account named in `/etc/deployer-handoff/<name>.conf`, restarts the unit named there, and puts the
previous version back if the unit does not stay up. Deployer chooses the package; where it goes, as whom
and what is restarted is fixed in that root-owned file. Anything that can start a run of such an
environment can therefore replace that service's code, and nothing more.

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
- Every step has one setting it did not declare itself, **Only when** (`onlyWhen`): a reference to an
  earlier step's result. Filled in, the step is skipped when that value is empty, zero or false, and then
  has no output. This is the whole of "conditions": the decision is always made by an earlier step (a
  query that counts what there is to do, say), never by an expression. It is not an engine feature
  either: `ProviderRegistry` wraps every registered step in `ConditionalStep`, which adds the field to the
  step's descriptor (so forms, validation and the approval summary know it like any other field) and
  checks it before running the step. `RunExecutor` is unchanged. **Skipping must be an answer, never a
  mistake**: the value must be exactly one reference (checked on save), and a reference that leads nowhere
  (a misspelt column, a query that returned no row) fails the run (`Expressions.EvaluateReference`),
  because the step skipped by a slip may be the one that changes the database before a deployment. Only
  a reference to a step that was itself skipped counts as "no", so a chain of dependent steps skips together.
- A step that needs the user returns `StepResult.AwaitInput` describing the prompt (select / confirm /
  text). The engine persists the run as `WaitingForInput` and stops. When the user answers, the same step
  is executed again with `IStepContext.Input` set. This is how "a dropdown populated with builds and a
  button" exists without the engine or the UI knowing what a build is.

### Built-in step types (`Deployer.Core/Steps`)

| Key | Does |
| --- | --- |
| `source.list-releases` / `source.list-builds` / `source.list-tags` / `source.list-merges` | Fetch items from the project's source (`list-merges`: merged pull or merge requests, optionally only those merged into one branch) |
| `input.select` | Pause; user picks one item of a list |
| `input.confirm` | Pause; user confirms (cancel the run to decline) |
| `deploy.artifact` | Download an item's artifact and deploy it to an environment |
| `deploy.require-deployed` | Fail unless the item was already deployed successfully to an environment |
| `deploy.list-deployed` | List the items successfully deployed to an environment |
| `source.download` | Download an item's artifact into a folder of the file area and unpack it, so later steps can use the files it carries |
| `data.export` | Save the content of an environment to a file (a database to a backup file), if its target type can be exported |
| `data.query` | Run a query from a file against an environment that holds data; the rows are the output, and nothing the query does is kept |
| `data.compare` | Run a query from a file and compare its rows with a file of expected rows; differences are reported (and stop the run only if asked to) |
| `data.run-script` | Run a script from a file against an environment that holds data |
| `data.replace-with-copy` | Replace what one environment holds with a copy of what another holds, if the replaced one's settings allow it |
| `data.download-new` | Copy the files an environment holds (a storage account) into a folder, skipping those already there unchanged; never deletes |
| `file.copy` / `file.move` | Copy, or move/rename, a file; the destination name can hold `{date}`, `{month}`, `{name}`, `{ext}`… |
| `file.compress` | Replace a file with a zip of it, unless it is compressed already |
| `file.newest` | The most recently written file of a folder that matches a pattern |
| `file.keep-newest` | Delete all but the newest N matching files of a folder |

"Environment B only after environment A" is composition, not a feature: put `deploy.require-deployed (A)`
before `deploy.artifact (B)`, or populate B's dropdown from `deploy.list-deployed (A)`.

Built-in steps are written against `Deployer.Abstractions` only (`IStepContext`), exactly as a step shipped
by a provider module would be. Keep them that way.

File steps are deliberately small and know nothing of what the files are: "keep seven daily backups and
twelve monthly ones" is two operations composed from them, not a backup feature. A step that produces a
file returns `{path, name, size, modified}`, and any file field takes that result or a typed path.

**The file area.** Every path a step uses is inside one folder on the server (`Files:Root`, default
`files` in the working directory), resolved by `FileArea` (`IStepContext.Files`): no absolute paths, no
`..`, no links. Whoever may edit an operation chooses those paths, so this is what keeps "can edit
projects" from meaning "can read and overwrite the server's disk". A step, built-in or from a module, that
touches the file system must go through `IStepContext.Files` and never open a path it was given directly.

**Exports.** An environment is the project's place on a hosting connection; what can be done there
depends on its target type. A target type may also implement `IExportProvider` (same key): then
`data.export` can save it to a file. The step only names the destination; what the file is and how it is
made belongs to the provider. A database is modelled this way (a server and login are a hosting
connection, one database is an environment whose target type exports and refuses deployments), so it needed
no new kind of record, form or endpoint. `IFileSourceProvider` is the same idea for target types that hold
files: the provider lists and opens them, and `data.download-new` decides which to fetch and where they go.

**Data.** `IDataProvider` is a third optional half of a target type, for one that holds data which can
be asked questions and changed by scripts: `QueryAsync` (must undo whatever the query did), `RunScriptAsync`
and `ReplaceWithCopyAsync`. The steps above are deliberately ignorant of what the data is. **The queries
and scripts are files the project's own builds carry** (`source.download` puts them in the file area), so
what "is anything pending", "is the structure as expected" and "apply the change" mean is decided by the
project, in its repository, reviewed with its code. Deployer never knows which migration tool a project
uses, and never runs a project's code: it runs the SQL a build shipped. A database change before a
deployment is then composition: download the build's scripts, `data.query` its status script, and give
the steps that change things an **Only when** that refers to the answer, so a build with nothing to change
is simply deployed.

- **A run uses the files it downloaded.** `source.download` unpacks into a folder of the run's own
  (`<folder>/<run id>`), so a run that waits at a prompt cannot end up running the script of a build that
  another run downloaded meanwhile. Folders older than a week are removed by the next download.
- **A query is undone, and says so when it could not be.** The provider rolls back what a query file did
  and must fail when the file stepped outside that (by committing for itself). That is a check, not a
  wall: the sure way to make a query harmless is a connection whose login may only read.
- **A script is all or nothing** unless its step has "Keep what was done when it fails" on: the provider
  must leave the data as it was when any part of the script fails. Turn it off only for a script that
  holds something which cannot be undone as a whole.
- Replacing is destructive, so the *replaced* environment must say it allows it (a setting of its target
  type, part of the approved state). A provider must refuse otherwise; the step cannot override that.
  Once the copy is made, swapping it in is not interrupted by cancelling the run. That setting is
  Deployer's guard only: the login still has whatever rights it has on the server, so **give a database
  that may be replaced its own connection and login**, apart from the one for a database that matters.
- `deploy.artifact` has a **Stand-in** setting for a package that only takes the real one's place for a
  while (a maintenance page while a database changes). It is recorded in the deployment history with a
  mark (`DeploymentRecord.StandIn`): the "what is deployed where" card shows it as what is there now, and
  says it is a stand-in, until something else is deployed; `deploy.require-deployed` and
  `deploy.list-deployed` leave it out, so the item never counts as deployed by it.
- Not built yet: a step that asks yes or no and undoes what the run did on "no", and a step that takes a
  named copy of a database to restore from. Both are needed before an operation changes a database whose
  content matters; until then the only way to decline is to cancel the run.

### Schedules

An operation may have a schedule (`ScheduleDto`: daily, weekly or monthly at a time of day in the server's
time zone, or every N minutes), saved with the project like its steps. `ScheduleWorker` wakes every 20
seconds and `Scheduler` starts the operations whose `NextRunAt` has passed, through the same
`RunService.StartAsync` everyone else uses (`StartedBy` = `schedule`). A schedule is only another way to
start a run: no step or engine code knows about it.

- A scheduled start is skipped while an earlier run of the same operation is unfinished (including one
  waiting for an answer), so runs never pile up.
- A start missed while the server was down happens once when it is back; the next is counted from then.
- Like the run queue, this assumes one server process.

### Approval of changes

Editing a project decides what its next runs do, so it is a way of running. `ApprovalService` keeps, per
project, the state someone holding `runs:write` last saved or approved (`Project.ApprovedJson`, a
`ProjectState`): the source, the environments, **the hosting connections those go through**, and every
operation's name, steps and schedule. Descriptions and notes are not part of it.

- A save by someone with `runs:write` approves what it saves. A save by anyone else that leaves the state
  different sets `ApprovalPending`. `ReviewAsync` runs before every save of a project, and
  `ReviewConnectionAsync` before every save of a hosting connection, for each project that uses it.
- While changes wait, the operations they touch cannot be started, by hand or by schedule
  (`Operation.SchedulePending`, checked by `RunService.StartAsync` and the scheduler; a change to the
  source, an environment or a connection touches every operation). **Nothing in the project or its
  connections can be edited**, by anyone (`EnsureOpen`, `EnsureConnectionOpenAsync`): the summary an
  approver reads is then of one person's one set of changes, and a save can never approve by accident.
- `POST /api/projects/{id}/approve` (with the state's version, so that what is approved is what was
  looked at) or `POST /api/projects/{id}/reject`, both `runs:write`. Rejecting puts the approved state
  back, connections included. To keep that possible, someone without `runs:write` cannot remove an
  approved environment or operation (their history would be gone for good).
- A project nobody with `runs:write` has saved has nothing to go back to: it waits, stays editable, and
  can only be approved. Saving it is never an approval.
- Runs already started are not affected: a run keeps the steps it started with.

What the approver reads (`ProjectApprovalDto.Changes`) is worked out by `StateChanges` from the two
states, with field labels from the catalog. Never let the editor supply that text, and when something new
starts to influence what a run does, add it to `ProjectState` and to the description. Credentials are not
in the state (changing one needs `credentials:write`); which credential is used is.

### Targets that build what they publish

Most targets are handed a package (`IDeploymentProvider.DeployAsync`). Some build it themselves from a
commit, on a machine and under an account Deployer has no access to, because what they hold (signing
keys) must not be Deployer's to read. Such a target type also registers an `IPublishProvider`:
`ListVersionsAsync` (what the next release can be called) and `PublishAsync` (item, chosen version, a
secret typed for the run). The steps are `publish.list-versions` and `publish.commit`; the attempt is
recorded in the deployment history like any other. Deployer never receives what was built.

`Deployer.Providers.FDroid` is the first: hosting provider `fdroid-publisher` (the publisher's Unix
socket on the same server, no credential) and target type `fdroid-app`. The publisher is a separate
program (not in this repository) that owns the keystore, builds in a throwaway sandbox, signs, updates
the repository and tags the commit; it answers only the account Deployer runs as, and decides for itself
whether a commit may be published.

### Secrets typed during a run

`input.secret` asks in a password box (`InputKind.Secret`). The answer goes from the request into
`RunSecrets`, a singleton that exists in memory only; the run's row records only that an answer came.
The step's output is a reference (`ISecretAccess.Keep`), and a step that needs the secret calls
`context.Secrets.Reveal`. The engine takes every held secret out of log lines, summaries and errors
before they are stored, and forgets the run's secrets when it ends. A restart loses them: the step that
needs one then fails and says so. Never put a typed secret in a step's output, a variable or a file.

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
- Migrations are additive: `scripts/add-migration.sh Name` adds one to every engine. A committed migration
  is never edited or regenerated, because deployed databases have already applied it. (Before the first
  deployment, 2026-12-23, there was a single `Initial` migration that was rebuilt on every model change;
  that is over.) The server applies pending migrations when it starts.
- Portability rules for the model: no `HasColumnType`, no raw SQL, no engine functions; `DateTime` (UTC)
  instead of `DateTimeOffset` (SQLite cannot sort it); max length on every indexed string (MySQL
  requires it); enums stored as strings; keys are client- or app-assigned GUIDs (`ValueGeneratedNever`).
- Supporting another engine = a new `Deployer.Data.X` project plus one case in `Server/Database.cs`.

## Secrets

- Secret fields (`FieldKind.Secret`) exist only on credential types. They are encrypted with ASP.NET Core
  Data Protection before being stored, are write-only through the API (a blank value on save keeps the
  stored one), and are decrypted only to build the `ProviderContext` for a provider call.
- Data Protection keys: with `Secrets:KeyDirectory` set, the key ring is kept in that folder, apart from
  the database, so a database dump alone cannot decrypt credentials. **That folder must be backed up with
  the database**: without its keys every stored secret has to be entered again. Without the setting
  (local development) the keys are stored in the application database, beside the ciphertext.
- The key files themselves are not encrypted; the folder's permissions protect them. To go further, add
  `ProtectKeysWith…` (a certificate or a key vault) in `Program.cs`.

## Hosting

- The server hosts the client: one process serves the API and the Blazor WebAssembly files
  (`MapStaticAssets`), and `Server/Hosting/ClientPage.cs` answers every other address with `index.html`.
- `Hosting:PathBase` (for example `/deployer`) serves everything under a folder, for a reverse proxy that
  gives the application part of a site. The proxy passes the path on unchanged. The client has only
  relative addresses, so the one thing that changes is `<base href>`, which `ClientPage` rewrites.
- `index.html` loads `_framework/blazor.webassembly.js` by its plain name. Do not switch to the
  `#[.{fingerprint}]` placeholders (`OverrideHtmlAssetPlaceholders`): publishing the server leaves them
  unresolved, and the published page then loads nothing.
- When there is a `wwwroot` beside the binaries (published output), the content root is that folder, so
  the server works from any working directory.
- `deploy/` holds the packaging and install scripts for a Linux server; `deploy/README.md` explains them.

## Access: users, roles and tokens

- **Users** sign in with a name and a password (`UserService`). Passwords are stored as salted PBKDF2
  hashes (`PasswordHasher`) and there are deliberately no rules about what a password must be.
- **Roles** are named sets of permissions (`RoleService`). A user's permissions are the union of their
  roles'; a user with no role can do nothing. The Administrator role is built in (seeded by the model,
  fixed id), grants `*`, and cannot be changed or deleted; all other roles are defined in the UI. The
  services refuse any change that would leave no enabled user holding `*`.
- **Permissions are the scopes** in `Deployer.Shared/Access.cs` (key, short label, description); the UI
  and `GET /api/me` list them from there. Areas: projects, hosting, credentials, runs, tokens, users.
  Reads and writes are separate per area, and `runs:write` is the one that can cause a deployment. Every
  action declares the single scope it needs with `[RequireScope]`. Code never tests a role or user name.
- **One way into the API**: `Authorization: Bearer dpl_…`, checked by `Server/Auth/ApiAuthentication.cs`.
  The token is either a *session* (what `POST /api/session` returns for a correct password; 30 days) or an
  *access token* a user made for a program. Both are rows of `ApiToken`, stored only as SHA-256 hashes,
  and both act as their user: on every request the token's scopes are intersected with what the user's
  roles grant at that moment, so changing a role or disabling a user takes effect at once. A token
  without a user is not valid.
- A caller can only create tokens with scopes it holds itself, and only for itself unless it has
  `users:manage`. A token's name and scopes can be changed later (`PUT /api/tokens/{id}`) under the same
  rule for whatever is added; its secret never changes. A token whose scope is `*` has no list of its own:
  it does whatever its user's roles allow, now and after they change.
- **The web UI is just another API client.** It keeps its session token in the browser. There is no
  cookie, no UI-only endpoint and no bypass, so anything a person can do in the UI a script or agent
  acting as the same user can do through the API, and nothing more. The UI hides what the user's
  permissions do not allow, but that is a courtesy: the server decides.
- The only actions that answer without a token are the ones that hand one out: `GET/POST /api/setup`
  (creates the first user, an administrator, and works only while there are no users) and
  `POST /api/session`.
- `Deployer.Server user …` / `token …` on the server's command line (`Auth/AdminCommand.cs`) create users,
  reset passwords and create tokens directly in the database, for bootstrapping and lost passwords.
- **Nothing works without a user**, in development as well. There was once a setting that trusted requests
  from the server's own machine; it was removed on purpose. Do not add trusted addresses, a development
  bypass or an anonymous mode: a developer signs in like anyone else, and tools use an access token.
- Runs record the name of the user who started them (`StartedBy`).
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
