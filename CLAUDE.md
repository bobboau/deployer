# Deployer

Web application that takes builds and releases from code hosts and deploys them to environments, through
user-configured **operations**. ASP.NET Core (MVC API controllers) + Blazor WebAssembly + EF Core, .NET 10.

Read `docs/ARCHITECTURE.md` before changing anything structural. The rules below are the short version.

## Rules that must not be broken

1. **No provider is special.** GitHub and Azure are the first *plugins*, not part of the application. Their
   names, API shapes and settings may appear only inside `src/Deployer.Providers.*` and in
   `src/Deployer.Server/ProviderModules.cs`. Never write `if (providerKey == "github")`, never add a
   GitHub/Azure-specific column, DTO property, controller, page or form. `ArchitectureTests` fails the
   build if a provider name appears in neutral code. Do not weaken that test; move the code.
2. **The UI is generated from the catalog.** The client references only `Deployer.Shared` and renders
   providers, credential types and step types from `GET /api/catalog` (`FieldDescriptor` lists rendered by
   `ConfigForm.razor`). A new provider or step type must need zero client changes. If a form needs
   something new, add a `FieldKind`, not a special-case form.
3. **Operations are the product; steps are the unit of behaviour.** The application does not "have a deploy
   feature". It has step types that operations sequence. New capability = new `IOperationStep`, not a
   branch in the engine, an endpoint or a page. The engine (`RunExecutor`) must stay ignorant of what steps do.
4. **One model, every database.** `DeployerDbContext` is shared by SQLite (local) and MySQL (deployed). No
   `HasColumnType`, raw SQL or engine-specific functions; `DateTime` in UTC, never `DateTimeOffset`; max
   length on indexed strings. Migrations exist per engine, in `Deployer.Data.Sqlite` and
   `Deployer.Data.MySql`, and must always be changed together.
   **The application is deployed** (first real database: 2026-12-23). Migrations are additive: after a
   model change run `scripts/add-migration.sh Name`. Never edit, regenerate or delete a migration that
   has been committed, and never wipe a database to get out of a migration problem.
5. **Secrets** go in `FieldKind.Secret` fields of a credential type. They are encrypted at rest and never
   returned by the API. Do not put secrets in provider/environment config fields.

6. **Every API action requires a permission** (`[RequireScope(ApiScopes.X)]`, or `[Authorize]` for the few
   that anyone signed in may call). People sign in as **users**; a user has the permissions of their
   **roles** and nothing else; the built-in Administrator role grants everything. Signing in yields a
   session token and scripts use access tokens, and both are the same `Bearer` mechanism acting as a
   user, so the browser UI is an ordinary API client: never add an endpoint or a path that bypasses it,
   and never add UI-only server behaviour. Whatever the UI can do, the API (and so the `deployer` skill)
   can do. The only anonymous actions are the ones that hand out a session (`/api/setup`,
   `POST /api/session`). New capability that needs guarding = a new scope in `Deployer.Shared/Access.cs`,
   never a check on a role name or a user name. **Nothing works without a signed-in user, in development
   too**: no trusted addresses, no bypass setting. **Do not add password rules** (length, characters,
   expiry): the owner has decided against them.

7. **Account details live on hosting connections, not environments.** A `HostingConnection` (provider,
   account-level settings, credential) belongs to no project. An environment only maps a project onto a
   connection: target type plus the few settings that locate the project there. If a setting would be
   typed identically for two environments in the same account, it belongs on the connection
   (`IHostingProvider` fields), not on the target type (`IDeploymentProvider` fields). Never put a
   credential or account identifier on an environment.

8. **Offer choices, not paste boxes.** If a provider can list the valid values of a field, the field is
   `Lookup = true` (with `DependsOn` for what it needs first) and the provider's `LookupAsync` returns them.
   Every choice has a human-readable `Label`; identifiers go in `Description`, and when the stored value is
   an opaque id, keep its name with `StoreLabelAs`. The UI renders all of these with `Combo.razor`
   (filter by typing, free text still allowed). Use `Combo` for any pick-from-a-list control; do not add
   bare text inputs for values that can be enumerated, and never show an id where a name is available.

9. **Editing a project is a way of running it.** Whatever someone without `runs:write` changes about
   what runs do (source, environments, the hosting connections they use, operations' names, steps and
   schedules) waits for approval by someone who has it. Until it is approved or rejected the operations
   it touches cannot be started, and nothing in the project can be edited by anyone; rejecting puts the
   approved state back (`ApprovalService`, `ProjectState`). A save is never an approval of waiting
   changes. The summary the approver reads is computed by the server from the stored settings
   (`StateChanges`); never add a free-text reason from the editor in its place. Anything new that can
   change what a run does belongs in `ProjectState`.

10. **Secrets typed during a run stay in memory.** A prompt of kind `Secret` (`input.secret`) never
    reaches the database, the log or the API (`RunSecrets`); steps hand on a reference and call
    `context.Secrets.Reveal` where the secret is used. Do not store one, write it to a file, or pass it
    on a command line.

## Operating the running application

Use the project skill `deployer` (`.claude/skills/deployer/`): it starts the dev server and calls the API.
When you add or change an endpoint or scope, update that skill's `SKILL.md` in the same change.

## Commands

- Run: `dotnet run --project src/Deployer.Server` (http://localhost:5276, SQLite file `deployer.db`)
- Test: `dotnet test`
- First user on a server: open the UI (it offers to create the administrator while there are no users), or
  `dotnet run --project src/Deployer.Server -- user create --name me --password …`
- Model change: `scripts/add-migration.sh Name` (adds the migration to both engines)
- Package and install on a server: `deploy/package.sh`, then `deploy/install.sh` there (see `deploy/README.md`)

## Hosting rules

- The client uses **relative addresses only** (`href="projects/new"`, `api/...`), because the application
  may be served under a folder (`Hosting:PathBase`); the server rewrites `<base href>` in `index.html`.
  Never write an address starting with `/` in the client.
- Published output must run from any working directory and with no settings but environment variables.

## Known gaps (deliberate, not yet built)

- Permissions are per kind of thing (projects, hosting, credentials, runs, tokens, users), not per item:
  a role cannot yet be limited to particular projects or environments.
- Sign-in is by password only (no single sign-on, no second factor) and failed attempts are slowed, not
  locked out.
- Only one worker process is supported (run queue and environment locks are in-process).
