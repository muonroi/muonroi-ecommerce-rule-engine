# SaaS shell roadmap (host/tenant, editions, billing)

Pattern reference: ASP.NET Zero / ABP-style SaaS shell — adopted as a
*model*, not as a dependency (no framework purchase/embedding). The goal is
that auth, tenancy and editions are shaped correctly from day one so later
features (billing, impersonation, audit UI) slot in without a rewrite.

## Done now (auth foundation)

- **Host vs tenant:** a host admin (platform side, pseudo-tenant `host`,
  `IsHostAdmin`) manages tenants; every other user belongs to exactly one
  tenant/shop (`Users.TenantId` → `Shops.TenantId`).
- **Roles + permissions:** tenant `Admin` / `User` roles with per-feature
  permissions — `workflows.manage`, `pdf.manage`, `campaigns.manage`,
  `users.manage`, `settings.manage`, `dashboard.view`, plus host-only
  `tenants.manage`. Admin gets all tenant permissions; User gets
  workflows/pdf/dashboard. Enforced server-side on mutation endpoints
  (403 with Vietnamese guidance) and on the admin API.
- **Accounts:** email/password (PBKDF2-HMAC-SHA256), session JWT (Bearer +
  HttpOnly cookie) carrying `tenant/role/hostAdmin/permissions` claims.
  Public registration always creates a `User` in the chosen tenant.
- **Edition/subscription placeholder:** `Shops.Edition` +
  `SubscriptionStatus` + `SubscriptionEndsAt`. Edition is seeded from the
  verified license tier at startup (Enterprise on the public demo).
- **Activation token** embeds `tenant + edition + tier + role +
  permissions` and requires login (401 anonymous).
- **Admin API:** `GET /api/admin/tenants` (host only),
  `GET /api/admin/users` (tenant admin, own tenant; host may pass
  `?tenantId=`), `GET /api/admin/dashboard` (tenant-scoped counts, recent
  runs, license tier/edition). SDK: `client.admin.*` in
  `@muonroi/ui-engine-client` ≥ 0.3.1.
- **Seeded public demo accounts:** tenant admin `demo@muonroi.com` /
  `Demo@12345`, host admin `host@muonroi.com` / `Host@12345`.

## Done in the OSS components + SaaS shell round (2026-12-21)

- **`@muonroi/ui-engine-components` 0.3.0 (OSS, npm):** framework-free Web
  Components over contract+client — `<mu-workflow-canvas>` (drag/drop,
  True/False branch ports, pan/zoom), `<mu-node-palette>` (contract groups
  + search), `<mu-properties-panel>` (schema-generated form) and
  `<mu-app-shell>` (sidebar, topbar, user menu, tenant display/switcher,
  `--mu-*` design tokens, vi/en). Headless graph/form/palette logic exported;
  embed proof at `/components-demo.html` on the demo (palette/form react to a
  node definition added to the contract object — same path as a BE release).
- **Studio SaaS shell:** the demo Studio now runs inside `<mu-app-shell>`
  (real component, installed from npm) with a permission-aware sidebar.
- **Dashboard home:** real stats from `GET /api/admin/dashboard` (workflow /
  PDF template / user counts, runs, edition + license tier, recent runs),
  Vietnamese login/locked states for anonymous and under-permissioned users.
- **Admin UI (read-only):** tenant admin sees own-tenant users
  (`/api/admin/users`); host admin sees all tenants (`/api/admin/tenants`)
  plus per-tenant users via the shell tenant switcher. Server still
  enforces (403), UI hides/locks what the permission set cannot do.

## Next (in order)

1. **Admin mutations:** invite users by email, change roles, suspend users;
   create/suspend tenants from the host UI (API + UI).
2. **Tenant lifecycle:** create/suspend tenant, invite users by email,
   password reset, email verification, login rate-limiting/lockout.
3. **Editions as data:** `Edition` entity (name, feature flags, limits —
   workflows/users/runs), tenant ↔ edition assignment, feature checks
   driven by edition + license tier together.
4. **Billing:** Stripe/PayPal subscription checkout + webhooks driving
   `SubscriptionStatus` (trialing/active/past-due/cancelled), invoices.
   Deliberately not in this round.
5. **Impersonation:** host admin "login as tenant admin" with audit trail
   and a visible banner (ASP.NET Zero style), time-boxed.
6. **Organization units:** tree inside a tenant (branches/departments),
   permission scoping per unit.
7. **Audit UI:** who changed what (already have IMLog + run history;
   add a queryable audit table + admin screen), settings management UI
   (host vs tenant settings, `settings.manage`).

## Non-goals for now

- Multi-tenancy data isolation beyond `TenantId` columns (no per-tenant
  database/schema), SSO/SAML, 2FA — revisit when a paying tenant needs it.
