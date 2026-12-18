# InfraOrgIT API

InfraOrgIT API is the backend and MCP server of InfraOrgIT. It owns the
inventory model, permissions, credentials, SSH/SFTP operations, audit log and
the tools an AI client can call.

The API has no separate user interface: the pages shown below are served by
[InfraOrgIT Web](https://github.com/SenseiKiritof/InfraOrgITWeb). Screenshots
use fictitious demo data.

## What it does

- **Inventory**: providers, environments, servers, applications, versions,
  deployments, proxy routes and projects, with the relationships the diagram
  and the project pages use.
- **Access control**: Keycloak login through the backend-for-frontend,
  `SystemAdmin` master data, `ServerAdmin`/`ServerOperator` per environment and
  a generated OpenAPI contract.
- **Remote operations**: SSH console, SFTP/FTPS file transfer, command
  templates, application actions and network reachability tests executed from
  the server.
- **Host monitoring**: read-only SSH probes for CPU, RAM, swap, disk and load;
  overview and history series (one-minute samples for 7 days, five-minute
  samples for 90 days) with configurable warning and critical thresholds.
- **HAProxy monitoring**: read-only discovery over SSH, opt-in per instance,
  Data Plane API or stats endpoint, one-minute metrics for 7 days and
  five-minute metrics for 90 days, routes, servers, protocol counters,
  certificate metadata and backend-to-application reconciliation.
- **Certificates**: `/api/certificates` inventory with host TLS probes and opt-in
  SSH fallback, import and RSA/ECDSA self-signed generation, encrypted private
  keys with audited exports, deployment to HAProxy storage, HAProxy files or
  nginx with backup/reload verification/rollback, and ACME DNS-01 orders with
  manual or webhook TXT publishing and automatic renewal orders.
- **OS lifecycle**: hourly read-only OS release checks with endoflife.date
  target/EOL data, per-server LTS policy and manual checks.
- **Database queries**: read-only queries through the server's local client
  over SSH, 20-second timeout, write/transaction-escape blocking and execution
  log entries.
- **Inventory transfer**: `/api/data` export as versioned `.infraorgit.json`
  with checksum, import preview and replace only into an empty local SQLite
  instance with a pre-import backup.
- **MCP**: inventory and HAProxy read tools with structured content, the
  action tools (`run_application_action`, `run_server_action`,
  `set_haproxy_server_state`, `run_reachability_tests`), the agent approval
  tools (`get_mcp_agent`, `request_mcp_permission`), resources and prompts over
  `/mcp` (Streamable HTTP), for IDE assistants and agents.
- **Desktop tunnels**: the tunnel API accepts the authenticated BFF session as
  well as a personal token with `tunnels:operate`, so the desktop reuses the
  Web login.
- **Credential distribution**: server credentials are shared
  (installation-wide) or owned by one user, with optional offline use. Each
  desktop enrolls an RSA device key (`/api/devices`) and downloads credentials
  encrypted for that device only (`/api/server-credentials/{id}/download`);
  downloads are audited as `CredentialDownload`, cached copies are invalidated
  by the credential version, and revoking a device drops them. Personal
  credentials are download-only and cannot be assigned to servers or the file
  transfer credential.
- **Connection policy**: a per-installation `Server`/`Client`/`Auto` row in
  MySQL, default `Auto`; `Server` keeps console/files/actions on the API and
  relays allowlisted Local tunnels and deployments, while `Auto` uses the
  client when the first SSH hop is reachable and the desktop has a key-based
  agent or a downloaded credential, and falls back to the server otherwise.
  `Client` uses the desktop agent or downloaded credential for all four. The
  row is shared by every API node in a cluster. `GET
  /api/connection-policy` accepts the BFF session or a `tunnels:operate` token;
  `PUT` is SystemAdmin-only. Direct console/actions are projected to
  `CommandExecutions`, file operations to the `FileTransfer` audit kind.
- **Agent approval**: each MCP client is approved once by its owner with
  individual permissions; action calls then need no per-call decision.
- **Audit**: MCP calls, console sessions, actions, tests and tunnel events,
  with a tamper-evident hash chain and an optional external anchor.

## HAProxy

`/api/haproxy` exposes discovered instances, clusters, runtime actions, routes,
servers, live and historical metrics, certificate metadata and protocol
counters. Discovery uses SSH in read-only mode and monitoring must be enabled
explicitly: monitoring never changes the HAProxy configuration. Configuration
changes are separate explicit operations: raw configuration and structured
route edits go through change plans with diff preview, snapshots and rollback,
clusters check consistency and apply node by node with a canary, and
certificates accept PEM upload, replace and delete. The client reaches the
Data Plane API directly over HTTPS or through an SSH forward, and supports a
stats-only mode for older versions. Metrics keep one-minute samples for 7 days
and five-minute samples for 90 days. Every server in `/servers` reports the
inventory applications reconciled by `IP:port`, with the applications of the
reconciled backend routes as fallback. Metric, protocol, route, server,
certificate and instance timestamps are serialized as UTC. HAProxy instance certificate writes
store metadata only and never keep private keys; the separate `/api/certificates`
inventory keeps private keys encrypted for deployment. See
[HAProxy management](https://github.com/SenseiKiritof/AllInfraOrgIT/blob/main/docs/architecture/haproxy-management.md)
for the transport and permission model.

## Connect an MCP client

1. Sign in to the web app and create a personal token from the user menu
   (`/tokens`). Choose `mcp:read` for read-only clients or
   `mcp:read mcp:operate` when the client must request actions. The token is
   shown once.
2. Point the MCP client at `https://<your-instance>/mcp` and send the token as
   a bearer token. OAuth clients can discover the resource metadata at
   `/.well-known/oauth-protected-resource` and use Keycloak for authorization
   instead of a personal token.
3. Read tools and resources work immediately. Action tools need an approved
   MCP agent with an individual permission (or a legacy `McpGrant`) and the
   environment operator right.

### Reading the inventory

The read tools return their payload twice: a `text` block with the JSON and
`structuredContent` with the same object, plus an `outputSchema` in
`tools/list`. Clients that can consume structured content should read that
field and ignore the text; the two are always the same JSON.

Each read tool carries `readOnlyHint: true`. The action tools carry
`readOnlyHint: false`, `destructiveHint: true` for
`run_application_action`, `run_server_action` and
`set_haproxy_server_state`, and `destructiveHint: false` for
`run_reachability_tests` and the agent tools. A client can use the
annotations to tell a read from a side effect without parsing descriptions.

Every list accepts `offset` next to `limit`, so a large inventory can be
walked page by page: skip `offset` rows and stop when a page comes back
empty. The ordering is deterministic, but the response carries no total, so
count the rows client-side.

![Personal API tokens with scopes, creation, expiry, last use and state](docs/screenshots/tokens.png)

### Agent approval and permissions

`confirm=true` is not a human confirmation. The first action call creates a
**Pending** MCP agent, keyed by the API token or OAuth client. The owner
approves it once from `/approvals` with individual permissions
(`reachability.run`, `actions.run`, per environment or all), then edits or
revokes them at any time. Denying or revoking an agent also revokes the
personal API token that created it; the client needs a new token and a new
approval. OAuth clients are revoked in Keycloak. Action tools:

1. check scope, approved agent, permission (or legacy grant) and environment
   role;
2. return `{ "status": "agent_approval_required", "agentId": … }` while the
   agent is Pending or Denied, and
   `{ "status": "permission_required", "permissionRequestId": … }` when the
   permission is missing;
3. execute directly after approval, without a per-call approval row.

```mermaid
sequenceDiagram
    participant AI as MCP client
    participant API as InfraOrgIT API
    participant You as You (browser)

    AI->>API: run_reachability_tests(confirm=true)
    API-->>AI: agent_approval_required + agentId
    You->>API: POST /api/mcp/agents/{id}/approve (permissions)
    AI->>API: run_reachability_tests(confirm=true)
    API-->>AI: result
    AI->>API: request_mcp_permission(actions.run)
    You->>API: POST /api/mcp/permission-requests/{id}/approve
```

`get_mcp_agent` returns status, approved permissions and pending requests.
`request_mcp_permission` creates one Pending request per agent, action and
environment; the owner approves or denies it from the web UI.

## Credential distribution

Server credentials stay encrypted at rest with the API key
(`ServerAccess:CredentialKeys:*`). The desktop never asks the API for the
plaintext credential directly:

1. the desktop creates an RSA key pair per machine and keeps the private key in
   Electron `safeStorage`;
2. `POST /api/devices` registers the public key (`RSA 2048..4096`, desktop uses
   3072) and its SHA-256 fingerprint; each user can have at most 10 active
   devices;
3. `GET /api/server-credentials/downloadable` lists shared credentials assigned
   to an environment where the user is an operator, plus the user's own
   personal credentials;
4. `POST /api/server-credentials/{id}/download` with `{ "deviceId": … }`
   decrypts the stored secret server-side, encrypts an AES-256-GCM payload with
   RSA-OAEP for that device (AAD binds credential, device and key version),
   expires it after five minutes and records `CredentialDownload`;
5. the desktop decrypts it in memory and stores it in its vault only when
   `AllowOffline` is set. A version change invalidates the cached copy;
   `DELETE /api/devices/{id}` revokes the device and the next enrollment clears
   its secrets.

![Credential owners, offline flag and enrolled desktop devices](docs/screenshots/credentials.png)

## Desktop sign-in

InfraOrgIT Desktop prefers the BFF session already present in the instance tab.
Only when no web session is available does it use the Keycloak device flow on
the public client `infraorgit-mcp-desktop` (no client secret), then exchange the
refresh token for a BFF cookie:

- `POST /auth/desktop-session` is anonymous and rate-limited per client IP.
  The body is `{ "refreshToken": "..." }`; the API redeems it at Keycloak with
  the public desktop client, validates the returned `id_token`, provisions the
  user and sets the usual HttpOnly session cookie. It returns `204`.
- An invalid, expired or revoked refresh token returns `401`
  `desktop_session_invalid`; an unreachable or failing Keycloak returns `502`
  `oidc_error`. Arbitrary access tokens are never accepted and `id_token`
  signature, issuer, audience and lifetime are always validated.
- The rotated refresh token stays server-side in the encrypted session; it is
  never returned to the caller or written to logs. The BFF session lives for
  `Auth:DesktopSessionDays` (default 7, valid 1..90), independently of the
  shorter Keycloak refresh-token lifetime. Calling the endpoint again with the
  same desktop cookie extends that same session, so the desktop can renew it
  periodically without creating orphan sessions.
- `Oidc:DesktopClientId` defaults to `infraorgit-mcp-desktop` and must match the
  public Keycloak client; the confidential BFF client is not used for this
  exchange.

## Session theme

- `GET /api/session` returns `theme` (`light`, `dark` or `system`).
- `PATCH /api/session/theme` requires the `Session` policy plus CSRF and Origin,
  accepts `{ "theme": "light|dark|system" }` and returns `204`.
- The preference is stored per user in `Users.Theme`; existing users default to
  `system`.

## Desktop downloads

The current Electron client uses Chromium's native download for server
attachments and its blob bridge for generated API results; there is no desktop
download-mode setting. The signed-ticket endpoints below remain for API
compatibility, but the Electron client does not use them:

- `GET /api/desktop/downloads/capabilities` reports whether signed URLs are
  enabled.
- `POST /api/desktop/downloads/tickets` creates a short-lived ticket bound to
  the current user, server and path. It accepts only a cookie session with
  CSRF; an API token cannot create tickets.
- `GET /api/desktop/downloads/{token}` is anonymous by design because the
  ticket is the credential. It is one-time, expires, streams the file without
  holding a lock, and is audited.

Set `DesktopDownloads:Enabled=false` to disable new tickets and invalidate
already-issued ones; `TicketLifetimeSeconds` defaults to 120 and
`PublicBaseUrl` is needed only behind a proxy with a different origin.

Tickets are metadata only: user, server, normalized path and timestamps; the
raw token and file content are never stored. For GDPR storage limitation,
`DesktopDownloads:RetentionDays` defaults to 30 and a background job deletes
expired ticket rows past that window (consumed or not).
`DesktopDownloads:CleanupIntervalMinutes` defaults to 1440 and the first pass
runs shortly after startup. Audit rows keep their separate 180-day retention
policy.

![MCP agents page with pending agents, individual permissions and Approve/Deny buttons](docs/screenshots/approvals.png)

## Run the API

The supported way to run the whole product is the published-image stack in
[AllInfraOrgIT](https://github.com/SenseiKiritof/AllInfraOrgIT):

```bash
git clone https://github.com/SenseiKiritof/AllInfraOrgIT.git
cd AllInfraOrgIT
cp deploy/.env.example deploy/.env   # replace the CHANGE_ME_* secrets and image tags
deploy/scripts/check-env.sh deploy/.env
make up-images
```

The API image runs the EF migrations. For local development with source,
Hot reload and the test suite, see [`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md).

## API contract

The executable OpenAPI contract is
[`openapi/InfraOrgIt.Api.json`](openapi/InfraOrgIt.Api.json) (OpenAPI 3.1.1).
It is generated from the code; CI fails if it drifts. The domain draft and the
route inventory are in
[`../AllInfraOrgIT/docs/api`](../AllInfraOrgIT/docs/api).

## Learn more

- [InfraOrgIT Web](https://github.com/SenseiKiritof/InfraOrgITWeb) — the user
  interface.
- [`../AllInfraOrgIT/docs/security/permissions.md`](../AllInfraOrgIT/docs/security/permissions.md)
  — roles and environment permissions.
- [`../AllInfraOrgIT/docs/operations/mcp-tunnel-hardening.md`](../AllInfraOrgIT/docs/operations/mcp-tunnel-hardening.md)
  — MCP and tunnel hardening.
- [`docs/DEVELOPMENT.md`](docs/DEVELOPMENT.md) — stack, structure, commands,
  configuration, migrations, credential rewrap, security internals and
  observability.
