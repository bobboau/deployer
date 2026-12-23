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

- The API authenticates with access tokens: `Authorization: Bearer dpl_…`. Each token has scopes; each
  endpoint needs one scope. `GET /api/me` shows what the current caller holds and lists every scope.
- The local development server trusts requests from localhost (`Access:TrustLocalhost`), so no token is
  needed there and you have every scope.
- For a server that does not trust localhost (anything deployed), you need a token. `$D token` creates one
  in the *local* database with all scopes and saves it to `.claude/deployer.env`; `$D token
  projects:read,runs:read` creates a narrower one. For a remote server the user must give you a token:
  put `DEPLOYER_URL=` and `DEPLOYER_TOKEN=` in `.claude/deployer.env`. Never print, commit or paste a token.
- 401 means no valid token; 403 means the token lacks the scope. Say which scope is missing; do not try to
  work around it.

| Scope | Allows |
| --- | --- |
| `projects:read` | projects, environments, operations, environment status, deployment history |
| `projects:write` | create/change/delete projects, test connections |
| `hosting:read` / `hosting:write` | list / create, change, delete, test hosting connections |
| `credentials:read` / `credentials:write` | list / create, change, delete credentials (secrets are never readable) |
| `runs:read` | runs and their logs |
| `runs:write` | start runs, answer prompts, cancel — **this is what deploys** |
| `tokens:manage` | create and revoke tokens |
| `*` | everything |

## Before you act

Reading is always fine. These change things outside this conversation, so do them only when the user asked
for that outcome, and say what you are about to do first:

- starting a run of an operation that contains a deploy step, or answering a confirmation prompt in one;
- deleting a project or credential, revoking a token;
- anything at all against a server that is not localhost.

Look at an operation's steps (`GET /api/projects/{id}`) before starting it, so you know whether it deploys
and to which environment.

## Endpoints

`GET /api/openapi.json` is the exact, current contract (request and response schemas). Summary:

| Call | Scope | Purpose |
| --- | --- | --- |
| `GET /api/me` | any | caller name, scopes, all known scopes |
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
| `GET /api/tokens`, `POST /api/tokens`, `DELETE /api/tokens/{id}` | tokens:manage | `{name, scopes[], expiresInDays?}`; the secret is returned once |

## Running an operation

1. `POST /api/operations/{operationId}/runs` → a run with an `id`.
2. Poll `GET /api/runs/{id}` about once a second while `status` is `Queued` or `Running`.
3. `WaitingForInput`: read `pendingInput`.
   - `kind: Select` → answer with the `value` of one of `options` (show the user the labels if the choice
     is theirs to make).
   - `kind: Confirm` → answer `"yes"` to continue; to decline, cancel the run.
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
- Validation errors come back as a 400 with a precise message per problem; fix and resend.
- In a shell, write the JSON to a file and pass `@file` as the body, so `${…}` is not expanded by bash.

## When something is wrong

- Server log: `.claude/deployer-server.log` (when started with `$D start`).
- Local database: `src/Deployer.Server/deployer.db` (SQLite). Prefer the API; read the database only to
  debug the application itself.
- Design rules for changing the code are in `CLAUDE.md` and `docs/ARCHITECTURE.md`, not here.
