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
   **Until the first real deployment** (the user will say when), do not add migrations: after a model
   change run `scripts/reset-migrations.sh`, which rebuilds the single `Initial` migration for both
   engines and deletes the local database. After that point, `scripts/add-migration.sh Name` only.
5. **Secrets** go in `FieldKind.Secret` fields of a credential type. They are encrypted at rest and never
   returned by the API. Do not put secrets in provider/environment config fields.

6. **Every API action requires a scope** (`[RequireScope(ApiScopes.X)]`, or `[Authorize]` for the two
   that any token may call). The browser UI is an ordinary API client with a token; never add an endpoint
   or a path that bypasses token authentication, and never add UI-only server behaviour. Whatever the UI
   can do, the API (and so the `deployer` skill) can do.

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

## Operating the running application

Use the project skill `deployer` (`.claude/skills/deployer/`): it starts the dev server and calls the API.
When you add or change an endpoint or scope, update that skill's `SKILL.md` in the same change.

## Commands

- Run: `dotnet run --project src/Deployer.Server` (http://localhost:5276, SQLite file `deployer.db`)
- Test: `dotnet test`
- First access token on a server: `dotnet run --project src/Deployer.Server -- token create --name me`
- Model change (for now): `scripts/reset-migrations.sh`; after first deployment: `scripts/add-migration.sh Name`

## Known gaps (deliberate, not yet built)

- Access is by API tokens with scopes only: there are no user accounts, and the UI asks for a token. With
  `Access:TrustLocalhost` (on in Development only) local requests need no token and get every scope.
- Only one worker process is supported (run queue and environment locks are in-process).
