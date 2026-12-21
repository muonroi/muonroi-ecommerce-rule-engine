# Credentials vault + real email/Slack

Per-tenant credentials for the Studio, encrypted at rest, used by the
workflow engine for real sends. Studio UI is Vietnamese
(tab **Kết nối & khoá**); this doc is English like the rest of `docs/`.

## What it does

| Credential type | Values (write-only) | Used by |
| --- | --- | --- |
| `http-header` | `headerName` (default `Authorization`), `headerValue` | `http-request` node: config `credentialId` → server attaches the header at call time. `{{env:NAME}}` in headers still works as fallback. |
| `smtp` | `host`, `port` (587), `username`, `password`, `fromAddress`, `fromName` | `notification` node channel `email` (config `smtpCredentialId`, else first SMTP credential of the tenant) and campaigns. |
| `slack-webhook` | `webhookUrl` (`https://hooks.slack.com/…` only) | `notification` node channel `slack` (config `slackCredentialId`, else first Slack credential). |

Without a matching credential the notification node writes to the outbox
and the step effect says so explicitly ("chưa gửi thật vì shop chưa có
khoá…"). Dry-run never sends; it reports what *would* be sent and through
which credential (name + last4). A failed real send marks the step
`error`, records an outbox entry, and does not stop the workflow.
Facts after a notification step: `notificationChannel`,
`notificationSent`, `notificationOutbox`.

Sending itself is done by the Muonroi building-block connectors
(`Muonroi.Integration.Connectors`: `SmtpConnector` type `email` via
MailKit, `SlackWebhookConnector` type `slack`, resolved through
`IConnectorRegistry`) behind `INotificationSender`. See
[BUILDING-BLOCK-ADOPTION.md](BUILDING-BLOCK-ADOPTION.md) for why the
vault store is an adapter implementing Muonroi's
`IConnectorCredentialStore` instead of `EfConnectorCredentialStore`.

## Storage & encryption

- Table `TenantCredentials` (additive `CREATE TABLE IF NOT EXISTS` in
  `SeedData.EnsureVaultSchemaAsync`, safe on the live Postgres and on
  SQLite): `Id, TenantId, Name, Type, EncryptedValues, Last4,
  CreatedByEmail, CreatedAt`; unique `(TenantId, Name)`.
- `EncryptedValues` = base64(nonce ‖ tag ‖ ciphertext) of the JSON value
  dictionary, **AES-256-GCM**, with `tenantId + type` bound as associated
  data (a ciphertext copied to another tenant/type row does not decrypt).
- Key: config `Vault:Key` (env **`Vault__Key`**, base64 of 32 random
  bytes — `openssl rand -base64 32`), resolved through Muonroi.Secrets
  `ISecretProvider`. Without it a fixed development key is used and a
  warning is logged; the credentials API reports
  `vaultKeyConfigured: false` and Studio shows a banner. **Rotating the
  key makes existing credentials unreadable** — delete and re-create them
  after a rotation (test endpoint explains this in Vietnamese).
- Secrets are write-only: API responses carry `id, tenantId, name, type,
  typeLabel, last4, createdAt, createdByEmail` only. Logs, audit entries,
  run history, trace effect texts and outbox bodies contain name/type/
  last4 at most, never values. Connector error text is sanitized
  (URLs stripped, truncated) before it reaches an effect message.

## API

All endpoints require a signed-in user with the **`credentials.manage`**
permission (tenant Admin by default; host admin may target a tenant with
`?tenantId=` / body `tenantId`, defaulting to the `default` shop).
Tenant users are pinned to their own tenant. Anonymous → 401,
missing permission → 403, other tenant's credential → 404.

| Endpoint | Notes |
| --- | --- |
| `GET /api/studio/credentials` | `{ tenantId, vaultKeyConfigured, items[] }`, metadata only |
| `POST /api/studio/credentials` | `{ name, type, values, tenantId? }` → 201 metadata; 409 duplicate name; 400 with Vietnamese validation message |
| `DELETE /api/studio/credentials/{id}` | Hard delete; workflows referencing it error explicitly on next run |
| `POST /api/studio/credentials/{id}/test` | SMTP: connect check. Slack: sends a real test message (Slack has no ping endpoint). http-header: decrypt/format check. Returns `{ ok, message }` (Vietnamese, no secrets) |

Create/delete/test write `AuditLogs` entries (`credential.create` /
`credential.delete` / `credential.test`, name/type/last4 only) plus IMLog
audit events.

Dropdown options ride the existing contract mechanism:
`GET /api/ui/options` now also returns `httpCredentials`,
`smtpCredentials`, `slackCredentials` (`{value, label: "Name (••••last4)",
type}`) — **only for signed-in users, scoped to their tenant** (host:
requested tenant); anonymous callers get empty arrays. Node config fields
declare `optionsSource: httpCredentials | smtpCredentials |
slackCredentials` in `NodeCatalog`, so the properties panel needs no
component change.

## Campaigns

Campaign runs execute the graph per matched customer, so the notification
node behaviour above applies directly: with an SMTP credential configured
(selected on the node or first of tenant) the campaign sends real email;
without one it records outbox entries. `POST /api/studio/campaigns/run`
returns `sentReal` (count of real sends) and a `note` that states which
happened.

## Limits / next steps

- No credential rotation/versioning or per-credential usage stats; update
  = delete + re-create (workflows must re-select if the id changes —
  auto-pick by type avoids this for email/Slack).
- SMTP test connects but the package connector does not authenticate
  during `TestConnectionAsync`, so a wrong password only surfaces on the
  first real send (step error + outbox record).
- Slack webhook URLs are restricted to `*.slack.com`; generic webhooks
  belong in the `http-request` node with an `http-header` credential.
- SMS/Zalo channels remain outbox-only (no provider credential type yet).
