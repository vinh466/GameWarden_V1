# 06 · Security and access

## 1. Threat model (short)

| Asset | Threat | Main control |
|---|---|---|
| The VM | A panel user or a malicious mod/hook gains code execution as SYSTEM | Owner-only adapters; games, SteamCMD and hooks run as the non-admin user `gamewarden-run` ([ADR-0008](../decisions/0008-run-as-user-and-launch-chain.md)); explicit data-root ACL ([ADR-0009](../decisions/0009-data-root-acl-and-secrets.md)); no file manager |
| Worlds / saves | Accidental or malicious deletion, bad restore | Role limits, pre-operation backups, audit |
| Panel accounts | Password guessing, session theft on the wire | VPN-only binding, rate limiting, strong hashing, HttpOnly/SameSite cookies |
| Secrets (server passwords, webhook) | Leak through API, logs, UI | DPAPI at rest, never returned by API, log redaction |
| Game ports | Exposure to the internet | Firewall rules scoped to VPN ranges |
| Update channel | A tampered release runs as SYSTEM through the self-update | `SHA256SUMS` signed with a key held only in GitHub Actions; public keys compiled into Core; no signature, no update; `--allow-unsigned` only for a local Administrator ([ADR-0013](../decisions/0013-own-setup-and-update-engine.md)) |
| Runner pipe | A mod running as `gamewarden-run` fakes a Runner pipe | Core checks the pipe server's PID and start time (OQ-26) |
| Agent token | A stolen token controls a server or reads host data | Hashed at rest, scoped, expiring, CIDR-restricted, audited, revocable; diagnostics/admin need time-boxed windows; global kill switch ([15](15-agent-access.md)) |
| Agent prompt injection | A malicious log line or config tells the Agent to run something | No arbitrary shell in Core; tools are curated; scopes and admin windows; untrusted-output rule in the Agent playbook |

## 2. Network exposure

- The panel listens on `0.0.0.0:8765` but accepts a connection only when its **local** address is loopback or inside a configured VPN range (defaults: Radmin `26.0.0.0/8` **[Unverified: Radmin range — spike S7]**, Tailscale `100.64.0.0/10`). Binding to the VPN address itself would fail whenever the VPN adapter comes up after the service (OQ-28). Friends mostly use Radmin VPN, so its range is also the default remote scope for game ports.
- Accepting connections on a LAN or public address requires an explicit Owner setting and shows a permanent warning banner.
- Game-port firewall rules are created per instance and scoped to the configured **remote VPN CIDRs**. Rule name: `GameWarden:<instanceId>:<port>/<proto>`. Removed when the instance is deleted.
- Tailscale users MAY additionally restrict friends with Tailscale ACLs (game ports + panel port only).

## 3. HTTP-only decision and mitigations

Decision: [ADR-0005](../decisions/0005-http-only-over-vpn.md). Traffic is not TLS-encrypted by GameWarden; confidentiality relies on the VPN tunnel (Tailscale uses WireGuard; Radmin VPN states it encrypts traffic **[Unverified — spike S7]**).

Mitigations:

1. VPN-only binding (above).
2. Cookies `HttpOnly` + `SameSite=Strict`; `Secure` cannot be set without HTTPS.
3. CSRF header token on all state-changing requests.
4. Session lifetime: 7 days sliding, 30 days absolute; logout everywhere on password change.
5. Consequences accepted: no PWA install prompt, no web push, browsers mark the site "Not secure".

## 4. Authentication

| Item | Rule |
|---|---|
| Accounts | Local accounts (username + password). Discord login is a later option (OQ-04). |
| Password storage | ASP.NET Core Identity `PasswordHasher` (PBKDF2) |
| Password policy | ≥ 10 characters; no other composition rules |
| Throttling | 5 failed attempts per username per 15 min → 15 min lock; per-IP limit as well (10 sign-in or setup attempts a minute) |
| Owner creation | Only during first-run setup, **only from loopback** (on the VM), and only with the one-time setup token from the installer; requests with a `Host` header that is not an allowed host are rejected (DNS rebinding) (OQ-22) |
| Agent tokens | `gw_agent_…` bearer, hashed at rest, scoped, expiring (1–90 days), optionally network-restricted; accepted **only** on `/api/v1/agent/*` ([15](15-agent-access.md), [ADR-0023](../decisions/0023-agent-clients.md)) |
| Owner lock-out recovery | `gamewarden owner reset-password` on the VM, as local Administrator |

## 5. Authorization

**MVP:** the Owner is the only account and holds every permission ([ADR-0011](../decisions/0011-mvp-scope-and-direction.md)). Roles, scopes and invites below are built in milestone M6; the API declares the permissions from the start so that M6 is additive. A 2026-11-23 research note on the M6 options (identity, invites, role granularity and panel UX) is [23](23-users-and-roles.md); the accepted direction is [ADR-0036](../decisions/0036-users-roles-and-per-server-access.md). The matrix below stays the base until the implementation phases change it.

### 5.1 Permissions

| Permission | Meaning |
|---|---|
| `system.read` / `system.manage` | View / change system settings, prerequisites, notifications |
| `users.manage` | Users, invites, role bindings |
| `audit.read` | Read the audit log (Owner only; others see the activity feed) |
| `adapters.read` / `adapters.manage` | View / add, change, reload adapters |
| `instances.create` | Create new instances (global scope only) |
| `instance.view` | See the instance on the dashboard: status, players, the Overview tab, its activity feed |
| `instance.details.read` | See jobs and job logs, the backup list, schedules and the mod list (OQ-22) |
| `instance.connectInfo` | Use the Share button (address, port, password) |
| `instance.control` | Start / stop / restart |
| `instance.console.read` | Read console output |
| `instance.console.write` | Send allow-listed console commands |
| `instance.console.writeAny` | Send any console command |
| `instance.settings.read` / `instance.settings.write` | View / change settings |
| `instance.update` | Install / update game files |
| `instance.backup.create` | Take a backup |
| `instance.backup.restore` | Restore or download a backup |
| `instance.mods.manage` | Change mods and turn them on or off (*Mods on*, [13 §4.11](13-mods.md#411-api-and-cli)) |
| `instance.schedule.manage` | Change schedules |
| `instance.delete` | Archive or purge the instance |

### 5.2 Roles

| Permission | Owner | Admin | Operator | Player |
|---|:-:|:-:|:-:|:-:|
| `system.*`, `users.manage`, `adapters.manage` | ✓ | – | – | – |
| `audit.read` | ✓ | – | – | – |
| `adapters.read` | ✓ | ✓ | ✓ | ✓ |
| `instances.create` | ✓ | ✓ (global binding only) | – | – |
| `instance.view`, `instance.connectInfo` | ✓ | ✓ | ✓ | ✓ |
| `instance.details.read` | ✓ | ✓ | ✓ | – |
| `instance.control` | ✓ | ✓ | ✓ | – |
| `instance.console.read`, `instance.console.write` | ✓ | ✓ | ✓ | – |
| `instance.console.writeAny` | ✓ | ✓ | – | – |
| `instance.backup.create` | ✓ | ✓ | ✓ | – |
| `instance.settings.read` | ✓ | ✓ | ✓ | – |
| `instance.settings.write`, `instance.update`, `instance.backup.restore`, `instance.mods.manage`, `instance.schedule.manage`, `instance.delete` | ✓ | ✓ | – | – |

[ADR-0036](../decisions/0036-users-roles-and-per-server-access.md) narrows this base: `instances.create` and
`instance.delete` become Owner-only until backups exist, Player loses `adapters.read`, and the game-integration
permissions (`instance.players.*`, `instance.admins.manage`, `instance.announce`, `instance.save`,
`instance.restart.request`) join the catalog in [23 §5.2](23-users-and-roles.md#52-permission-catalog). The code's
`PanelRoleCatalog` is the implemented matrix from Phase 0a (#108); the endpoint checks that use it are built in
Phase 0b (#PR-PLACEHOLDER).

### 5.3 Rules

- Code checks **permissions**, never role names. Roles are named permission sets; adding a role needs no code change.
- A role binding has a scope: `global` or `instance:<id>`. Effective permissions = union of all bindings that cover the target.
- `Owner` is a flag on the user, always global, and cannot be removed from the last Owner.
- Only Owners manage users and invites (M6; OQ-05).
- The panel hides actions the user lacks; the API enforces regardless.
- `404` (not `403`) for instances the user cannot view, to avoid revealing them.

### 5.4 Invites

1. Owner creates an invite: role, scope, expiry (default 24 h).
2. Panel shows a link `http://<panel>/invite/<token>` to send privately.
3. Friend opens it over the VPN, chooses username + password; the token is consumed.
4. Owner can revoke unused invites, disable users, and change bindings at any time.

### 5.5 Agent clients

An Agent client is a separate, audited identity with its own permissions and tokens (not a panel role). It cannot use the panel, CLI or management API; its token is accepted only on `/api/v1/agent/*`. The Owner selects a preset (Observer, Operator, Debugger, Full) or individual permissions. `TrustedFull` is the only wildcard and is warned about. Destructive/admin permissions additionally need a time-boxed `Admin` window; sensitive diagnostics need a time-boxed `Diagnostics` window. The global `Agents.Enabled` switch rejects every Agent token. See [15](15-agent-access.md).

## 6. Secrets

- Stored under `secrets\`, encrypted with DPAPI in the `CurrentUser` scope of LocalSystem, so only SYSTEM can decrypt them ([ADR-0009](../decisions/0009-data-root-acl-and-secrets.md)). The `LocalMachine` scope is not used: it lets any local process decrypt.
- Secrets that a game keeps in its own config file (e.g. Palworld `AdminPassword`) are plaintext in that file and in backups of it. Accepted (OQ-14): downloading a backup needs `instance.backup.restore`, which only Owner and Admin hold.
- A secret an adapter marks `generate` gets a random value when the instance is created (ADR-0022 decision 5). It is stored like any other secret, and the Owner may replace it in the Settings tab.
- A game's readiness/stop HTTP API is reached on `127.0.0.1` through an internal port, which gets no firewall rule; its admin password is a secret (ADR-0022 decisions 3–4).
- API returns only `{ "set": true|false }`; values can be replaced, never read back.
- Exception: `instance.connectInfo` MAY include the game password if the instance setting `sharePasswordWithPlayers` is on (default **on** for friends-only use; Owner can turn it off).
- All logs (Core, job, console capture of the launch line) pass through a redactor that replaces known secret values with `***`.

## 7. Adapters, hooks and mods are code

- **Hooks** are PowerShell scripts; **mods** (e.g. BepInEx plugins) are DLLs loaded by the game. Both execute code on the VM.
- Therefore:
  - Only Owners can add or change adapters.
  - Anyone with `instance.mods.manage` can effectively run code with the **game process identity**. Games, SteamCMD and hooks therefore run as the non-admin user `gamewarden-run` ([ADR-0008](../decisions/0008-run-as-user-and-launch-chain.md)), which can write only to instance folders and `tools\steamcmd` ([ADR-0009](../decisions/0009-data-root-acl-and-secrets.md)). SYSTEM never executes a file from a path that this user can write.
  - All instances share `gamewarden-run`, so a mod in one instance can change another instance's files. Accepted for friends-only use.
  - The panel shows a warning when granting Admin to a user: "Admins can install mods, which run code on this machine."

## 8. Audit

- Every state-changing API call creates an `AuditEvent`: who, what, target, result, timestamp, source IP.
- Shown in the activity feed in friendly form ("An restarted valheim-main"), and in full on the Audit page.
- Agent requests are audited separately in `agent_audit`: every call, including reads, denials and auth failures, with the Agent client, token, action, outcome, request id and duration ([15](15-agent-access.md)).
- Retention: 180 days (configurable).
