# Muonroi building-block adoption

This demo doubles as a real-world integration test for
[muonroi-building-block](https://github.com/muonroi/muonroi-building-block):
prefer its packages over hand-rolling, and record honestly where they
compose, where they friction, and what should improve upstream. Package
APIs below were verified in the building-block source + Quickstart
samples (READMEs can drift); every package named here is on NuGet at
**3.0.0** (checked 2026-12-21).

Already in use before this round: `Muonroi.RuleEngine.Core`,
`.DecisionTable`, `.DecisionTable.Web`, `.Runtime.Web`,
`.SourceGenerators`, `Muonroi.Pdf`, `Muonroi.Governance` (license),
`Muonroi.Logging` (+ `.Console`, ECS, masking).

## Need → package → status

| Need | Muonroi package | Status |
| --- | --- | --- |
| Real SMTP email | `Muonroi.Integration.Connectors` (`SmtpConnector`, MailKit) | **Replaced** — `INotificationSender` delegates to the connector via `IConnectorRegistry` |
| Real Slack message | `Muonroi.Integration.Connectors` (`SlackWebhookConnector`) | **Replaced** — same path |
| Credential-store contract | `Muonroi.Integration.Abstractions` (`IConnectorCredentialStore`) | **Adapter** — vault implements the contract; see friction notes on `Integration.Persistence` |
| Encrypted credential storage | `Muonroi.Integration.Persistence` (`EfConnectorCredentialStore`, DataProtection) | **Adapter (own store)** — metadata/last4/listing, AES-GCM env key, SQLite support missing upstream |
| Named secret resolution | `Muonroi.Secrets` (`ISecretProvider` / `ConfigurationSecretProvider`) | **Replaced** — vault key resolved through it; no DI extension upstream, registered manually |
| Symmetric encryption helper | `Muonroi.Core` `MCryptographyExtension` | **Not used** — AES-CBC without authentication; vault uses AES-256-GCM (BCL) |
| Password hashing | `Muonroi.Auth` `BCryptPasswordHasher` | **Replaced** — new hashes BCrypt; legacy PBKDF2 still verifies and upgrades on login |
| Session JWT | `Muonroi.Auth` `JwtService` (RSA, revocation, JWKS) | **Plan** — `GenerateToken(subject, lifetime)` has no custom-claims API; demo session needs tenant/role/permissions claims + cookie transport |
| Authorization policies | `Muonroi.AuthZ` (rule-engine policies, OPA, row security) | **Plan** — commercial; policy evaluation is complementary to the permission catalog, not a replacement for user/role management |
| Roles/permissions/users | `Muonroi.AspNetCore` `PermissionService<TPermission, TDbContext>` | **Plan** — requires `MDbContext` (`Muonroi.Data.EntityFrameworkCore`) + `MAuthenticateInfoContext`; adopting means re-platforming the DbContext and user model (Guid `MUser`) |
| Tenant resolution/context | `Muonroi.Tenancy` middleware + `Muonroi.Tenancy.Core` `TenantContext` | **Adapter** — ambient `TenantContext.CurrentTenantId` published from the session; package middleware not used (401s claim-less requests, breaks public demo endpoints) |
| Caching | `Muonroi.Caching.Abstractions` / `.Memory` / `.Redis` (commercial) | **Plan** — no current need (contract payload is process-cached); adopt Memory when a second cache appears |
| Background jobs/scheduling | `Muonroi.BackgroundJobs.Abstractions` + `.Quartz` | **Replaced (TTL cleanup)** — Quartz in-memory recurring job sweeps expired demo sessions every 10 min; workflow schedule ticker still app-owned. Provider module-initializer does not self-register without a direct type reference (see BILLING-DEMO-SESSIONS-ORG.md) |
| Messaging/events | `Muonroi.Messaging.Abstractions` / `.MassTransit` (commercial), `Muonroi.Mediator` | **Plan** — no broker in the demo; outbox table is the seam |
| Settings / feature flags | `Muonroi.Governance(.Abstractions)` license feature gates; `SystemSettingKey` in Core.Abstractions | **Partial** — license tiers already gate features; no general settings/flag store found |
| Audit | `Muonroi.Logging` IMLog audit (in use) + `IAuditable` (`Muonroi.Data.Abstractions`) | **Partial** — IMLog audit everywhere; DB audit table is app-owned (admin/vault actions) |
| Billing/subscription | `Muonroi.Billing.Abstractions` (record-only seam) | **Adapter** — `IBillingProvider` records run/checkout events, `IUsageAggregator` prices previews; subscription/invoice/checkout/webhook models are app-owned (no upstream concepts), checkout simulated + payment webhook stub (chuyển khoản/VNPay/MoMo khi mở thật) |
| Templating | `Muonroi.Templating.Scriban` | **Plan** — notification `{fact}` rendering is intentionally trivial for end users |
| HTTP resilience | `Muonroi.Resilience`, `Muonroi.Http` | **Plan** — HTTP node keeps its SSRF guard + retry; evaluate `UrlSafetyValidator` in Integration.Connectors for convergence |
| Quota | `Muonroi.Quota.Abstractions` | **Adapter** — tier presets + store/tracker check workflow quota; usage computed from DB and synced in; users/runs-per-month dimensions missing upstream, in-memory store resets all tenants |

## Integration notes (evidence from this round)

### What composed smoothly

- **Connector execution model.** `IServiceTaskConnector.ExecuteAsync(
  ConnectorContext)` mapped cleanly onto the workflow engine: vault values
  become `Credentials` (`smtpHost/…`, `webhookUrl`), message becomes JSON
  `Config`, `TenantId` flows through, `ConnectorResult` maps to step
  ok/error. `AddMBuiltInConnectors()` + `IConnectorRegistry.Resolve("email"
  | "slack")` needed zero glue beyond DI registration. The SMTP connector
  sent through a local test SMTP server unmodified (MailKit), and the
  Slack connector is trivially stubbed via `IHttpClientFactory`.
- **Credential-store contract.** Implementing `IConnectorCredentialStore`
  over the vault was a thin adapter (tenant-scoped get/save/delete), so
  future building-block consumers can share the same store.
- **Secrets provider.** `ISecretProvider` is tiny and exactly the seam
  needed for the vault key; swapping `ConfigurationSecretProvider` for a
  real vault later touches one registration.
- **Password hasher.** `BCryptPasswordHasher` dropped in behind the
  existing `PasswordHasher` facade; legacy-hash verification + upgrade on
  login kept demo/host accounts working.
- **Ambient tenant context.** Publishing the session tenant into
  `TenantContext.CurrentTenantId` (AsyncLocal) is one small middleware;
  anything downstream reading the ambient tenant now agrees with the app.
- **Contract-driven UI.** Adding vault dropdowns needed only
  `optionsSource` entries in `NodeCatalog` + arrays in `/api/ui/options`;
  the OSS properties panel rendered them with no ui-engine release.

### Friction / gaps

- **`EfConnectorCredentialStore` is not yet a vault.** No name/type/last4
  metadata, no listing, no update-by-name; `GetAsync` looks the row up by
  id only and relies on the DataProtection purpose string for tenant
  isolation (wrong tenant → exception, not empty); the DataProtection key
  ring is not persisted by default, so credentials die on redeploy unless
  the host adds key persistence; `AddMConnectorPersistence` is
  Npgsql-only and `ConnectorDbContext` hard-codes a `jsonb` column and
  captures the tenant query filter at model-build time. The entity comment
  says "AES-256-GCM" but the implementation is ASP.NET DataProtection
  (AES-CBC + HMAC by default).
- **`Muonroi.Secrets` has no DI extension and no encryption/vault
  implementation** — it is a config reader. Fine as a seam, but the name
  promises more; a `AddMSecrets()` + key-ring/vault provider would help.
- **`MCryptographyExtension` is AES-CBC, unauthenticated, key = SHA256 of
  a string.** Not suitable for credential storage; either upgrade to
  AES-GCM with explicit key material or document it as obfuscation-grade.
- **`SmtpConnector.TestConnectionAsync` does not authenticate**, so
  "test connection" passes with a wrong password. It also hard-codes
  `StartTlsWhenAvailable` (no implicit-TLS 465 option) and error strings
  are English/raw (`SMTP error: …`) — hosts must sanitize/translate.
- **`SlackWebhookConnector.TestConnectionAsync` only validates the URL
  shape** (host contains "slack"); a real test must send a message. That
  asymmetry (SMTP connects, Slack fakes) should be documented in the
  connector metadata so UIs can label the button honestly.
- **Connector credential keys are stringly-typed and undocumented in
  metadata** (`smtpHost`, `webhookUrl`, …). `ConnectorMetadata` has
  `CredentialFields`/`FieldSchema` slots, but the built-in SMTP/Slack
  connectors do not populate them, so hosts hard-code the mapping.
- **`AddMBuiltInConnectors` registers everything** (SQL, Redis, Jira/
  Confluence/Notion/GitHub presets…) and pulls StackExchange.Redis +
  BouncyCastle transitively even if you only want email/Slack. A
  selective registration (`AddMConnectors(o => o.Email().Slack())`) or
  split packages would slim hosts.
- **`Muonroi.Auth` is heavy for just a hasher** (Fido2/WebAuthn, OIDC,
  JwtBearer, Caching.Memory). `JwtService.GenerateToken` cannot add
  custom claims, which blocks replacing the demo session JWT (tenant/
  role/permissions) without forking. An overload taking claims, plus a
  cookie-transport helper, would make Auth adoptable incrementally.
- **AuthZ / PermissionService assume the full Muonroi data stack**
  (`MDbContext`, `MAuthenticateInfoContext`, Guid users). There is no
  incremental path for an app with its own DbContext/user table — the
  most likely adoption starting point. A storage-agnostic permission
  evaluator + EF adapter over arbitrary user tables would change that.
- **Tenancy middleware is all-or-nothing**: it 401s any request without a
  tenant claim, so mixed public/authenticated apps cannot use it as-is.
  An options flag (`AllowAnonymous`, claim name, header fallback order)
  would make it composable.
- **Duplicate concepts to converge**: three credential stories
  (Secrets provider, Integration credential store, Core crypto helper),
  two HTTP executors (app SSRF-guarded node vs Integration `HttpConnector`
  + `UrlSafetyValidator`), two audit stories (IMLog audit vs DB audit
  table vs `IAuditable`). Each pair needs a stated canonical path.

### Suggested upstream improvements

1. `Integration.Persistence`: metadata columns (name/type/last4/created),
   list API, tenant-scoped `GetAsync` returning empty, persisted
   DataProtection keys (or AES-GCM with env key), provider-agnostic
   registration (SQLite + Postgres), fix the AES-GCM comment.
2. Built-in connectors: populate `CredentialFields`/`FieldSchema`,
   authenticate in SMTP test, implicit-TLS option, typed error codes
   instead of raw English strings.
3. Selective connector registration to avoid Redis/SQL/preset bloat.
4. `Muonroi.Auth`: custom-claims token API + cookie session helper;
   split password hashing into a light package or Core.
5. `Muonroi.Tenancy`: anonymous-friendly middleware options.
6. Permission/AuthZ: storage-agnostic core so existing apps can adopt
   without re-platforming their DbContext.
7. ui-engine: a first-class `optionsSource` resolver hook in the
   properties panel (host currently mirrors options into `fieldOptions`);
   credential-picker field type with "manage credentials" affordance.

## Migration plan (auth/tenant/permission)

Not replaced this round — the demo's host/tenant/role/permission shell
works and a forced swap would break accounts/license for no user gain.
Incremental path, each step independently shippable:

1. **Done**: BCrypt hashing (Muonroi.Auth), ambient `TenantContext`
   (Tenancy.Core), vault on Integration contracts/connectors.
2. Session JWT → `Muonroi.Auth` once custom claims exist upstream (or a
   thin claims-adding wrapper if upstream accepts the API); keep cookie +
   Bearer transport and fresh-DB permission checks.
3. Permission checks → AuthZ rule policies for resource/action decisions
   *in addition to* the catalog (e.g. row-level rules), keeping the
   catalog as the grant model.
4. User/role storage → `PermissionService` only together with a
   `MDbContext` migration of the whole app (data layer decision, not an
   auth decision); until then the app tables remain canonical.
5. Tenant resolution → package middleware once it supports anonymous
   endpoints; until then the session-tenant adapter above.
