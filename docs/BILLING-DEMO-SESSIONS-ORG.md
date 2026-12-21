# Demo session isolation, billing, impersonation, org units

This batch turns the public demo into a per-visitor isolated workspace and
adds the SaaS shell pieces that were previously placeholders: plans/quota,
simulated checkout, audited host impersonation, and org units with
inherited permissions. Studio UI strings are Vietnamese; this doc is the
English engineering reference.

## 1. Per-visitor demo session isolation

- `POST /api/auth/guest` (one tap, "Dùng thử ngay") creates an ephemeral
  tenant `demo-<8 hex>` with a guest Admin user and a minimal seed clone:
  pricing + CRUD sample workflows, PDF template, products/customers/orders/
  promotions records, promotion rule, the 3 decision tables, sample org
  units, and a Free subscription. No email/password; the issued session
  token is the only credential (guest password hash is random/unusable).
- TTL is **2 hours of inactivity**. `UserAuthService.ResolveFreshAsync`
  slides `DemoExpiresAt` on activity (throttled to one write per 5 min)
  and rejects expired guest sessions with 401 even before the sweep.
- Cleanup runs through **Muonroi.BackgroundJobs (Quartz provider,
  in-memory store)**: recurring job `demo-session-ttl-cleanup` every
  10 minutes (`DemoSessionCleanupJob`), plus a startup sweep and an
  opportunistic sweep on guest creation. Deletion removes every tenant
  row across all tables (workflows, runs/steps, records, templates,
  outbox, executions, promotions, tables, PDF files, credentials, org
  units, subscription, invoices, audit, users, shop).
- Isolation is enforced server-side by `TenantScope`: a signed-in tenant
  user (guest, demo, impersonated) is always scoped to their own tenant —
  a foreign `tenantId` parameter is ignored; by-id endpoints check the
  row's tenant; anonymous callers can only read the public seeded tenants
  (`default`, `fashion-shop`), never a guest workspace. Host admin may
  target any tenant; a valid `X-Api-Key` is a trusted caller.
- Caps per demo session: plan quota (below) plus max 200 dynamic records;
  max active guest sessions configurable via `Demo:MaxActiveSessions`
  (default 200, 429 with a Vietnamese message beyond that).
- UI: guest button in the header + login modal; a persistent banner
  "Phiên dùng thử — shop riêng của bạn … dữ liệu tự xoá sau khoảng X phút
  không hoạt động".
- `POST /api/admin/demo/reset` (host only, audited) resets the public demo
  to clean seed: wipes accumulated data and extra/guest tenants, re-seeds
  `default`/`fashion-shop` (Enterprise), keeps the host account, license
  and env untouched.

## 2. Billing: plans, quota, simulated checkout

Plans (edition names normalized; legacy `Licensed` → `Pro`):

| Plan | Price (simulated) | Workflows | Users | Runs/month |
|---|---|---|---|---|
| Free | $0 | 5 | 3 | 100 |
| Pro | $19/mo | 50 | 20 | 5,000 |
| Enterprise | $99/mo | unlimited | unlimited | unlimited |

- Building-block seams: plans map onto `Muonroi.Quota.Abstractions`
  `TenantTier` presets (`Free`/`Professional`/`Enterprise`);
  `ITenantQuotaStore` + `ITenantQuotaTracker` perform the workflow check;
  `Muonroi.Billing.Abstractions.IBillingProvider` (record-only default)
  records billable run/checkout events; `IUsageAggregator` prices the
  preview. Usage itself is computed from the DB (distinct workflow names,
  user count, runs in the calendar month) and synced into the quota store.
- Soft block: creating a workflow/user or starting a manual/campaign run
  beyond quota returns 403 with a Vietnamese explanation and the upgrade
  path; existing data is never deleted or locked. Saving a new version of
  an existing workflow does not consume quota.
- API: `GET /api/billing/plans` (public catalog), `GET /api/billing/me`
  (subscription + usage + invoices), `POST /api/billing/checkout`
  (simulated: instant plan switch + simulated paid invoice, clearly
  labelled `simulated: true`), `POST /api/billing/cancel` (cancel at
  period end), `GET /api/billing/host/overview` (host: subscriptions +
  simulated MRR/revenue).
- Payment stub (chuyển khoản/VNPay/MoMo khi mở thật): `POST /api/billing/webhook/payment` accepts the event
  shape and logs the type but mutates nothing until a real adapter with
  signature verification (`Billing:PaymentWebhookSecret`) is configured.
  A real chuyển khoản/VNPay/MoMo adapter replaces the provider + checkout + webhook
  internals without changing the Studio surface.
- Studio: "Gói & thanh toán" tab with usage bars, plan cards, simulated
  checkout, invoice history; host sees the overview instead. New
  `billing.manage` permission (tenant Admin by default) gates changes.

## 3. Impersonation

- `POST /api/admin/impersonate {tenantId|userId}` — host admin only;
  targets the tenant's admin (or a specific user). Rejects impersonating
  another host admin, suspended users/tenants, and nested impersonation.
- The issued token carries `impBy`/`impEmail` claims. Effective identity
  is the target (host-only endpoints stay closed); `ResolveFreshAsync`
  kills the session if the impersonator stops being an active host admin.
- `POST /api/admin/impersonate/stop` re-issues the host session.
- Audit: `impersonation.start` / `impersonation.stop` rows, and admin /
  billing / org writes during impersonation are annotated with the
  impersonator. UI: persistent amber banner with an exit button; host
  tenant table gets a "Đăng nhập thay mặt" action.

## 4. Org units

- `GET/POST /api/admin/org-units`, `PATCH/DELETE /api/admin/org-units/{id}`
  (users.manage; host may target a tenant). Tree with parent/children,
  cycle guard, delete re-parents children and unassigns members.
- Assign via `PATCH /api/admin/users/{id} {orgUnitId}` (validated to the
  user's tenant). Permission grants on a unit are unioned into members'
  effective permissions and **inherit down the tree** (ancestors' grants
  apply), resolved fresh on every request. `tenants.manage` can never be
  granted via org units.
- Studio: org section in the admin tab (tree, create form with permission
  checkboxes, delete) + per-user department selector.

## Building-block composition notes (this batch)

Smooth:

- `AddTenantQuotaManagement()` + `AddRecordOnlyBilling()` compose in two
  lines; `TenantQuotaPresets` + `QuotaType.TotalWorkflows` map directly
  onto product limits; `BillableEvent`/`PricingPlan`/`UsageAggregator`
  needed no adapter types.
- BackgroundJobs Quartz in-memory store needs no schema/tables, and
  `AddOrUpdateRecurring<T>` is a clean one-liner once registered.

Friction / gaps (upstream proposals):

- **Registering `ITenantQuotaTracker` silently activates rule-engine
  throttling**: `RuleOrchestrator` optionally resolves the tracker and
  enforces `RuleEvaluationsPerSecond`/`ConcurrentExecutions` per rule,
  with in-memory counters that never decay and a Free-preset fallback for
  unknown tenants — pricing broke after ~10 evaluations in tests. The app
  decorates the store (`AppTenantQuotaStore`, engine-unlimited default)
  and syncs engine limits as unlimited; product quota stays at the
  product surface. Proposal: windowed/decaying counters, and an explicit
  opt-in for engine throttling instead of optional-DI activation.
- **Quota store is in-memory only and `ResetDailyCountersAsync` resets
  every tenant.** There is no per-tenant usage snapshot/set API, so a
  DB-backed host must reset-all + re-record before each check (what
  `BillingService.SyncQuotaAsync` does) — racy under concurrency and
  surprising. Proposal: `SetUsageAsync(tenantId, type, value)` and a
  persistent (EF) `ITenantQuotaStore`.
- **`QuotaType` has no Users/RunsPerMonth dimensions** (runs are
  per-hour/day). Product quota (users, runs/month) had to be checked
  outside the tracker. Proposal: add `TotalUsers`,
  `WorkflowExecutionsPerMonth` (or a generic custom-dimension key).
- **Billing abstractions are record-only by design** — no subscription,
  checkout, invoice, or webhook concepts. The app had to model
  `Subscription`/`BillingInvoice` itself; only metering/pricing seams
  were reusable. Proposal: subscription/invoice models + a chuyển khoản/VNPay/MoMo adapter
  package behind `IBillingProvider`, with webhook signature verification.
- **BackgroundJobs provider self-registration silently does not happen**
  when the host has no direct type reference to the provider assembly:
  the module initializer never runs and `AddBackgroundJobs` throws
  "No background job provider registered for type 'Quartz'" at startup.
  Workaround in `Program.cs`: touch a provider type
  (`typeof(QuartzJobScheduler).Assembly`) before registering. Proposal:
  provider packages should expose an explicit `AddQuartzBackgroundJobs()`
  (or the abstractions package should load provider assemblies by name).
- **BackgroundJobs/Quartz provider cannot host many schedulers in one
  process** (fixed scheduler name, `WaitForJobsToComplete`): the xUnit
  suite (many `WebApplicationFactory` hosts) broke with disposed
  `LoggerFactory` errors until the scheduler was gated behind the existing
  `Schedule:Enabled=false` test switch. Proposal: configurable scheduler
  instance name / test-friendly registration.
- **BackgroundJobs recurring registration is imperative at startup**
  (no attribute/hosted-service sugar, cron dialect is Quartz-specific and
  undocumented in the abstraction). Proposal: document cron format per
  provider; add `AddRecurringJob<T>(id, cron)` DI helper.
- Tenant isolation still hand-rolled (`TenantScope`) for the reasons in
  BUILDING-BLOCK-ADOPTION.md (tenancy middleware 401s anonymous traffic;
  AuthZ assumes the full Muonroi data stack). Org-unit inheritance is
  likewise app-level until AuthZ gains a storage-agnostic core.
