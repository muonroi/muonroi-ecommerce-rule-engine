# Admin write ops, real decisionTable/generatePdf nodes, labeled contract options

Backend changes for the Muonroi roadmap round. All schema changes are
additive (`ALTER/CREATE IF NOT EXISTS` in `SeedData`), so the live Postgres
upgrades in place on startup. Studio-facing strings are Vietnamese; this
doc is English.

## Admin write ops (`/api/admin`)

- Schema: `Shop.IsActive`, `AppUser.IsActive`, `AppUser.PermissionsJson`
  (explicit permission list, `null` = role default), `AuditLogs`,
  `GeneratedPdfFiles`.
- Permissions catalog with Vietnamese labels: `workflows.manage`,
  `pdf.manage`, `campaigns.manage`, `users.manage`, `settings.manage`,
  `dashboard.view`, plus host-only `tenants.manage`.
  `Permissions.For(role, isHostAdmin, explicitList)` — explicit lists win
  over the role default; `tenants.manage` is stripped for non-host users.
- Fresh permission checks: admin API, `GET /api/auth/me`,
  `POST /api/ui/activation-token`, the mutation gate in `Program.cs` and
  the PDF download endpoint reload the user/tenant from DB
  (`UserAuthService.ResolveFreshAsync`), so role/permission changes and
  suspensions apply immediately to already-issued tokens. Suspended user
  or tenant -> 403 with a Vietnamese message; host admin is never blocked
  by a tenant. Login and register also block suspended users/tenants.
- Endpoints:
  - `POST /api/admin/tenants` (host): `{tenantId, shopName, edition?,
    adminEmail, adminDisplayName?, adminPassword?}` -> 201
    `{tenant, admin, temporaryPassword}` (`temporaryPassword` only when
    generated, returned once). Duplicate tenant/email -> 409.
  - `PATCH /api/admin/tenants/{id}` (host): `{edition?, shopName?}`.
  - `POST /api/admin/tenants/{id}/suspend|activate` (host; cannot suspend
    the host tenant).
  - `POST /api/admin/users` (`users.manage`): tenant admin creates inside
    own tenant; host passes `tenantId`. -> 201 `{user, temporaryPassword}`.
  - `PATCH /api/admin/users/{id}`: `{role?, permissions?: string[]|null}`
    (`null` = back to role default). Guards: tenant scope, no granting
    `tenants.manage`, no self-demotion/self-suspend, cannot demote or
    suspend the last tenant Admin.
  - `POST /api/admin/users/{id}/suspend|activate|reset-password`
    (reset body optional; generated password returned once).
  - `GET /api/admin/audit?tenantId=&take=`: host sees all/filtered,
    tenant admin own tenant only.
  - `GET /api/admin/tenants|users` now include `isActive` and effective
    `permissions` (users also `explicitPermissions`).
- Every write writes an `AuditLog` row + IMLog audit entry. Passwords are
  never audited/logged.
- Startup no longer overwrites shop editions from the license tier;
  dashboard edition = `shop.Edition` when not `Free`, else license tier.

## Real `decisionTable` + `generatePdf` in generic workflows

- `decisionTable` config: `tableId` (required,
  `optionsSource="decisionTables"`) + `inputMapping` (one `column=fact`
  per line; empty = same-named facts). The engine loads the tenant table
  (fallback `default`), runs the real FEEL executor (also in dry-run,
  read-only), writes outputs back by column name plus
  `decisionTableMatched` / `decisionTableRow`. Missing table or executor
  error -> step error, run failed, clear Vietnamese message.
- `generatePdf` config: `templateId` (`optionsSource="pdfTemplates"`,
  empty = default template for `documentType`) + `documentType`. Renders
  a real PDF from current facts (`StudioPdfRenderer.RenderFromFactsAsync`:
  every fact as `{{fact}}`, aliases `{{name}}`, `{{total}}`,
  `{{customer.name}}`, `{{order.total}}`, derived items/totals, same HTML
  escaping). Dry-run renders and reports size but stores nothing. Real
  runs store `GeneratedPdfFiles`, set `pdfFileId` / `pdfDownloadUrl` /
  `pdfBytes` on the record and add an outbox `pdf` entry with the link.
- `GET /api/studio/pdf-files/{id}`: same-tenant session user (or host) or
  correct `ApiKey` header; returns `application/pdf` attachment.
- `GET /api/ui/options?tenantId=default` (public, names only):
  `{decisionTables:[{value,label,inputs,outputs}], pdfTemplates:[{value,
  label,documentType}], editions, permissions:[{key,labelVi}]}` with
  tenant-over-default dedupe.
- `approval` message renders `{fact}` like `notification`; condition /
  segment / validation `value` resolves `{{fact}}` before comparing.

## Labeled enum options + expression metadata (contract)

- Every enum option in `NodeCatalog` is `{value, labelVi, labelEn}`; the
  contract publishes `options:[{value,label:{vi,en}}]`. Stored values stay
  technical codes (e.g. operator `gte` = "Lớn hơn hoặc bằng" /
  "Greater than or equal"). Descriptions are plain sentences in vi/en —
  no raw `a|b|c` code lists. Covered: triggerKind, entity, operation,
  timing, scheduleKind, weekday, operator, method, channel, documentType,
  mode (discount vs shipping labels differ by node), tierOverride /
  requiredTier. No hit-policy field exists in the catalog.
- Config fields may carry `optionsSource` (`decisionTables` |
  `pdfTemplates`), `expression` (`{format, operators}`: setField formula
  `fact` with ` + - * / ( )` chips, http url/headers/body `{{fact}}`,
  notification/approval message `{fact}`, condition value `{{fact}}`),
  and `secret` (webhook-trigger secret).
- Agent manifest publishes the same labeled options + metadata.

## Webhook secret

- `webhook-trigger.secret` is `secret: true` in the contract, with
  friendly vi/en guidance (optional key, sender sends
  `X-Webhook-Secret`, concrete example, generate a long random key).
- The webhook endpoint compares secrets in constant time (SHA-256 digests
  + `FixedTimeEquals`). Response includes `runId`, `status`, `durationMs`,
  `error`, `trace` (per-step summary, also aliased as `steps`) and masked
  `output` — enough for a "send test" button. The secret never appears in
  the response, logs or run history.

## Tests

`backend/tests/MuonroiRuleEngine.Tests/RoadmapTests.cs` covers tenant/user
admin flows, suspension, immediate permission changes, reset password,
audit, decisionTable simulate (vip + total 600 -> `extraDiscountRate`
0.05 -> next node), generatePdf manual run + download + outbox + dry-run,
contract completeness (all options labeled, no raw-code descriptions,
secret flag), `/api/ui/options`, and webhook secret rejection/acceptance.
