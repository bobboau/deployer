---
name: deployer
description: Operate the Deployer application in this repository through its API - list and configure projects, environments, operations and credentials, start operation runs, answer their prompts, read run logs and deployment history, and manage access tokens. Use when asked to look at, check, set up, run, deploy or debug something *in the running application* (as opposed to changing its source code), or to verify a code change against the live app.
---

# Operating Deployer through its API

Everything the web UI can do is an API call, and this skill is how you make those calls. Use the helper
script in this folder; it knows the server address and the access token.

```bash
D=.claude/skills/deployer/deployer.sh     # run from the repository root
$D status                                  # is a server answering? is a token saved?
$D start                                   # build and start the dev server at http://localhost:5276
$D api GET /api/me                         # who am I and which scopes do I have
$D api GET /api/projects
$D api POST /api/operations/<id>/runs
$D api POST /api/runs/<id>/input '{"value":"build:123"}'
$D stop                                    # stop the server, if you started it
```

`api` prints the response JSON; on an HTTP error it prints the body (a list of messages under `errors`),
then `HTTP <code>` on stderr, and exits non-zero. Pipe through `python3 -m json.tool` or `jq` to read it.

## Access

- People sign in as users; a user can do what their roles allow (the built-in Administrator role:
  everything). The API authenticates every call with `Authorization: Bearer dpl_…`, which is either a
  user's session or an access token made for a program. Either acts as its user, with that user's
  permissions ("scopes") at most. `GET /api/me` shows who you are, your roles and scopes, and lists every scope.
- Every server needs a token, the local development one included: nothing works without a user.
  `$D token` creates one in the *local* database, acting as the skill's own administrator account
  `claude-skill` (created on first use), and saves it to `.claude/deployer.env`; `$D token
  projects:read,runs:read` creates a narrower one. **Do not run `$D token` on a database that has no users
  yet**: the UI offers "create the first user" only while there are none, so let the person do that first
  (`GET /api/setup` says whether it is still pending). For a remote server the user must give you a token
  made on its Access tokens page: put
  `DEPLOYER_URL=` and `DEPLOYER_TOKEN=` in `.claude/deployer.env`. Never print, commit or paste a token,
  and never ask for, store or send anyone's password: do not call `POST /api/session` yourself.
- Other servers each have their own settings file: `.claude/deployer-<name>.env`, used with
  `DEPLOYER_SERVER=<name> $D api …` (for example `DEPLOYER_SERVER=odin`). Without it the helper talks to the
  local development server. Say which server you are about to change before you change it.
- A deployed server may live under a folder: include it in the address, with no trailing slash
  (`DEPLOYER_URL=http://server/deployer`). Installing and updating a server is `deploy/README.md`, not
  this skill.
- 401 means no valid token; 403 means the token, or the user it acts as, lacks the scope. Say which scope
  is missing; do not try to work around it (for example by giving yourself a role).

| Scope | Allows |
| --- | --- |
| `projects:read` | projects, environments, operations, environment status, deployment history |
| `projects:write` | create/change/delete projects, test connections |
| `hosting:read` / `hosting:write` | list / create, change, delete, test hosting connections |
| `credentials:read` / `credentials:write` | list / create, change, delete credentials (secrets are never readable) |
| `runs:read` | runs and their logs |
| `runs:write` | start runs, answer prompts, cancel — **this is what deploys** |
| `tokens:manage` | create and revoke your own access tokens |
| `users:manage` | users and roles; see and revoke anyone's tokens |
| `*` | everything |

## Before you act

Reading is always fine. These change things outside this conversation, so do them only when the user asked
for that outcome, and say what you are about to do first:

- starting a run of an operation that contains a deploy step, or answering a confirmation prompt in one;
- deleting a project or credential, revoking a token;
- creating, changing, disabling or deleting a user or a role, or changing anyone's password;
- anything at all against a server that is not localhost.

Look at an operation's steps (`GET /api/projects/{id}`) before starting it, so you know whether it deploys
and to which environment.

## Endpoints

`GET /api/openapi.json` is the exact, current contract (request and response schemas). Summary:

| Call | Scope | Purpose |
| --- | --- | --- |
| `GET /api/me` | any | caller name, roles, scopes, all known scopes |
| `GET /api/catalog` | any | installed source providers, hosting providers, target types (each tied to a hosting provider), credential types and step types, each with the fields it needs. **Read this before writing a project**: keys and field names come from here, not from memory |
| `GET /api/projects` | projects:read | list |
| `GET /api/projects/{id}` | projects:read | whole project: source, environments, operations and their steps |
| `POST /api/projects`, `PUT /api/projects/{id}` | projects:write | create / replace the whole project |
| `DELETE /api/projects/{id}` | projects:write | delete with its history |
| `GET /api/projects/{id}/environment-status` | projects:read | what is currently deployed where |
| `GET /api/projects/{id}/deployments?limit=` | projects:read | deployment attempts, newest first |
| `POST /api/projects/test-source` | projects:write | try a source without saving: `{providerKey, config, credentialId}` |
| `POST /api/projects/test-environment` | projects:write | check an environment's target without saving or deploying: `{hostingConnectionId, targetTypeKey, config}` |
| `GET /api/hosting-connections`, `GET /api/hosting-connections/{id}` | hosting:read | connections to hosting services, with how many environments use each |
| `POST /api/hosting-connections`, `PUT …/{id}`, `DELETE …/{id}` | hosting:write | `{name, providerKey, config, credentialId}`; delete is refused while environments use it |
| `POST /api/hosting-connections/test` | hosting:write | try a connection without saving: `{providerKey, config, credentialId}` |
| `POST /api/lookups/source`, `/target`, `/step` | projects:write | live choices for a catalog field marked `lookup`: `{key, field, values, credentialId?, hostingConnectionId?, source?}` → `{ok, message, options[{value,label,description}]}`. Use these to find valid values (repositories, resource groups, apps, branches…) instead of guessing; store `value`, show the user `label` |
| `POST /api/lookups/hosting` | hosting:write | the same for hosting connection fields (e.g. the subscriptions a credential can see) |
| `GET /api/credentials`, `GET /api/credentials/{id}` | credentials:read | list / one (no secrets) |
| `POST /api/credentials`, `PUT /api/credentials/{id}`, `DELETE …` | credentials:write | `{name, typeKey, values}`; on update a blank secret keeps the stored one |
| `GET /api/projects/{id}/runs`, `GET /api/operations/{id}/runs` | runs:read | recent runs |
| `GET /api/runs/{id}` | runs:read | status, per-step status, pending prompt, log |
| `POST /api/operations/{id}/runs` | runs:write | start a run |
| `POST /api/runs/{id}/input` | runs:write | answer the pending prompt: `{"value": "…"}` |
| `POST /api/runs/{id}/cancel` | runs:write | cancel |
| `GET /api/tokens`, `POST /api/tokens`, `DELETE /api/tokens/{id}` | tokens:manage | your own tokens: `{name, scopes[], expiresInDays?, userId?}`; the secret is returned once. `?all=true` on the list, another `userId`, and revoking someone else's need users:manage |
| `PUT /api/tokens/{id}` | tokens:manage | `{name, scopes[]}`: rename a token or change what it is limited to; the secret stays the same. Scopes can be added only if the caller holds them; `["*"]` (only from a caller who holds `*`) makes it follow its user's roles. Someone else's token needs users:manage |
| `GET /api/users`, `POST /api/users`, `PUT /api/users/{id}`, `DELETE …` | users:manage | `{userName, displayName, password, isDisabled, roleIds[]}`; the password is write-only, and empty on update keeps it. Any password is accepted |
| `GET /api/roles`, `POST /api/roles`, `PUT /api/roles/{id}`, `DELETE …` | users:manage | `{name, description, scopes[]}`; the built-in Administrator role cannot be changed; a role in use cannot be deleted |
| `PUT /api/me/password` | any (session only) | `{currentPassword, newPassword}` |
| `GET /api/setup`, `POST /api/setup`, `POST /api/session`, `DELETE /api/session` | none / any | first-user setup and signing in and out: for people, not for this skill |

## Running an operation

1. `POST /api/operations/{operationId}/runs` → a run with an `id`.
2. Poll `GET /api/runs/{id}` about once a second while `status` is `Queued` or `Running`.
3. `WaitingForInput`: read `pendingInput`.
   - `kind: Select` → answer with the `value` of one of `options` (show the user the labels if the choice
     is theirs to make).
   - `kind: Confirm` → answer `"yes"` to continue; to decline, cancel the run.
   - `submitLabel` is what the UI's button says for this prompt (the `button` field of the step). Read it:
     it names what answering causes, such as "Publish to Prod".
4. Repeat until `Succeeded`, `Failed` or `Cancelled`. On failure `error` has the reason and `logs` the detail.

## Writing a project

Deploying needs three records, created in this order:

1. a **credential** (`POST /api/credentials`) — how to sign in;
2. a **hosting connection** (`POST /api/hosting-connections`) — the hosting service account plus that
   credential. It belongs to no project; reuse an existing one whenever it fits (`GET` them first);
3. the project's **environments**, each pointing at a connection and adding only the target type and the
   settings that locate this project inside that service.

A project is saved whole. Generate GUIDs for new environments and operations yourself (`uuidgen`) so steps
can refer to environments by id. When updating, `GET` the project, change it, `PUT` it back: anything you
leave out of `environments` or `operations` is deleted.

```json
{
  "name": "Example",
  "sourceProviderKey": "<key from catalog.sourceProviders>",
  "sourceConfig": { "<field key>": "<value>" },
  "sourceCredentialId": null,
  "environments": [
    { "id": "<guid>", "name": "Staging", "hostingConnectionId": "<hosting connection id>",
      "targetTypeKey": "<key from catalog.targetTypes whose hostingProviderKey matches the connection>",
      "config": { "<target field key>": "<value>" } }
  ],
  "operations": [
    { "id": "<guid>", "name": "Deploy to staging", "steps": [
        { "name": "builds",  "typeKey": "source.list-builds", "config": { "limit": "20" } },
        { "name": "build",   "typeKey": "input.select", "config": { "label": "Build", "items": "${builds}" } },
        { "name": "deploy",  "typeKey": "deploy.artifact", "config": { "environment": "<environment guid>", "item": "${build}" } }
    ] }
  ]
}
```

- For any field the catalog marks `"lookup": true`, call the matching `/api/lookups/…` endpoint to get the
  real choices (fill in the fields listed in its `dependsOn` first). When a field has `storeLabelAs`, also
  set that key to the chosen option's `label`.
- All config values are strings, including numbers and booleans (`"20"`, `"true"`).
- A step's result is available to later steps as `${stepName}` or a path such as `${build.commitSha}`.
- A project and each operation have `description` (one line) and `notes` (Markdown, any length; raw HTML in it is shown as text).
- An operation may carry `"schedule"`: `{"enabled": true, "kind": "Daily" | "Weekly" | "Monthly" | "Interval",
  "time": "02:30", "dayOfWeek": "Sunday", "dayOfMonth": 1, "everyMinutes": 60}` (only the members its kind
  uses matter). Times are in the server's zone (`serverTimeZone` in the catalog). The server answers with
  `nextRunAt` (UTC). Scheduled runs have `startedBy: "schedule"`. Leave `schedule` out, or set
  `enabled: false`, for an operation that only starts by hand. **Adding a schedule to an operation that
  deploys makes it deploy unattended**: do it only when the user asked for exactly that.
- **Changes made without `runs:write` wait for approval.** That covers the project's source and
  environments, the hosting connections they use, and operations' names, steps and schedules (descriptions
  and notes do not count). The project then has `approval: {pending: true, changes[], version, changedBy,
  canReject}`, the operations it touches have `waiting: true` and cannot be started, and **every further
  edit of the project or its connections is refused (400) until it is approved or rejected**. So make all
  the changes you intend in one save, then tell the user what is waiting and show them `changes`; do not
  work around it. Without `runs:write` you also cannot remove an approved environment or operation.
  With `runs:write`: `POST /api/projects/{id}/approve` with `{"version": "<approval.version>"}`, or
  `POST /api/projects/{id}/reject`, which puts the approved state back. **Approve or reject only when the
  user, having seen the changes, asked for it.**
- `input.secret` asks for a secret (`pendingInput.kind: Secret`). Never answer such a prompt yourself and
  never ask the user for the value: they type it into the page.
- `publish.list-versions` and `publish.commit` work with environments that build what they publish
  (target type `fdroid-app` on a `fdroid-publisher` connection: Android apps, signed by a publisher on the
  server). A publish operation is: `source.list-merges` → `input.select` → `publish.list-versions` →
  `input.select` → `input.secret` → `publish.commit` (`item`, `version`, `secret` referring to those
  steps). It signs and releases an app: **never start one or answer its prompts unless the user asked
  for exactly that, and never its secret prompt.**
- `source.list-merges` lists merged pull (or merge) requests, newest first, optionally only those merged
  into `branch`; each can go straight to `deploy.artifact` (its artifact is the code after the merge).
- An environment whose target is a hand-off folder installs on the server itself (a receiver there unpacks
  the package and restarts a service). Starting a run that deploys to one changes that service's code:
  treat it like any other deployment, and look at what the environment is before starting.
- `data.export` saves an environment to a file; it works for target types that can be exported (a
  database, for example) and fails with a clear message for the others.
- `data.download-new` mirrors the files an environment holds (a storage account, for example) into a
  folder of the file area: only new and changed files are fetched, nothing is deleted.
- Every step type has one more field, `onlyWhen`: a reference to an earlier step's result
  (`"${status.0.pending}"`). When set, the step is skipped (summary `Skipped`, no output) if that value is
  empty, 0 or false. Conditions are only ever this: an earlier step decides. It must be exactly one
  reference, and one that leads nowhere (a misspelt column, a query with no rows) fails the run rather
  than skipping; a reference to a step that was itself skipped skips.
- Database work is composed from `source.download` (unpacks a build's artifact into a folder of the run's
  own inside the one named; later steps name its files as `${files.path}/name.sql`), `data.query` (rows of
  a query file; what it does is rolled back, which only a read-only login makes certain), `data.compare`
  (a query's rows against a JSON file of expected rows), `data.run-script` (**changes the database**; all
  or nothing unless `"partial": "true"`) and `data.replace-with-copy` (**destroys what the replaced environment held**;
  refused unless that environment's own settings allow it). The SQL comes from the project's builds, not
  from the operation. Treat a run containing the last two like a deployment: look before starting it.
- `deploy.artifact` with `"standIn": "true"` deploys a temporary stand-in (a maintenance page) without
  counting the item as deployed; environment status shows it with `currentIsStandIn`, and the history with
  `standIn`.
- File steps (`file.*`) work only inside the server's file area; write paths relative to it
  (`backups/site/daily`), never absolute. `file.keep-newest` deletes files.
- Validation errors come back as a 400 with a precise message per problem; fix and resend.
- In a shell, write the JSON to a file and pass `@file` as the body, so `${…}` is not expanded by bash.

## When something is wrong

- Server log: `.claude/deployer-server.log` (when started with `$D start`).
- Local database: `src/Deployer.Server/deployer.db` (SQLite). Prefer the API; read the database only to
  debug the application itself.
- Design rules for changing the code are in `CLAUDE.md` and `docs/ARCHITECTURE.md`, not here.
