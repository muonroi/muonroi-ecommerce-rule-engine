# Project plan: applying the Muonroi Rule Engine + PDF Engine

Showcase domain: an **e-commerce pricing/order decision platform** — a single
domain that touches most of the library's power coherently: compiled rules,
decision tables/FEEL, dynamic promotions, risk/velocity, per-shop
multi-tenancy, audit trace, and invoice/quotation/decision-report PDFs.

Repository layout: `backend/` (ASP.NET Core API + tests) and `frontend/`
(Studio ES modules consuming `@muonroi/ui-engine-contract` /
`@muonroi/ui-engine-client`, built into the backend `wwwroot`). See the root
README for the full tree.

## Phase 1 architecture (built)

```
Client ──► ASP.NET Core API (minimal hosting + controllers, Swagger)
             │
             ├─ PricingService ──► RuleOrchestrator<OrderContext> (Muonroi.RuleEngine.Core)
             │     ├─ Hand-written rules: CART_VALIDATION → STOCK_ELIGIBILITY → CUSTOMER_TIER
             │     ├─ Source-generated [MExtractAsRule]: LOYALTY/SEASONAL/FIRST_ORDER
             │     │    (via GeneratedRuleAdapter fixing the metadata bug — RESEARCH.md 2.3)
             │     ├─ DECISION_TABLE_PRICING ──► IDecisionTableExecutor (FEEL)
             │     │    discount/shipping/tax tables persisted as JSON in SQLite, versioned
             │     ├─ COUPON_PROMOTION ──► dynamic promotions in DB (versioned, editable without redeploy)
             │     ├─ RISK_ASSESSMENT ──► velocity signals + execution history in DB
             │     └─ FINAL_PRICING ──► approve / review / reject + reasons
             │     AuditTraceHook (IHookHandler) records a per-rule trace (result, errors, duration)
             ├─ EF Core + SQLite: Shops (tenants), Promotions (versions), DecisionTables
             │    (JSON + version), Executions (input/output/trace audit)
             └─ PdfDocumentService ──► IMPdfService (Muonroi.Pdf): invoice / quotation /
                  decision-report PDF, per-tenant branding, header/footer + page counter
```

Principles: rules only read `OrderContext` + `FactBag`, never HTTP; every
decision is explainable via `reasons[]` + `trace[]`; `ExecutionMode.BestEffort`
so the API returns all reasons instead of throwing at the first failing rule.

## Phase 1 — MVP+ (done in this project)

| Item | Status |
|---|---|
| Compiled C# rules, DependsOn graph, Order/priority, FactBag, execution modes | ✅ |
| Source generator `[MExtractAsRule]` (with bug-fix adapter + SDK 9 pin) | ✅ |
| Hook/audit per-rule trace + persisted execution history | ✅ |
| FEEL decision tables (discount/shipping/tax), First hit policy, validator on upsert | ✅ |
| Dynamic promotions/coupons in DB, versioning, deactivate = new version | ✅ |
| Per-shop multi-tenancy: thresholds, discount caps, branding, own tables/fallback | ✅ |
| Reduced CEP-style risk/velocity (input signals + 1h execution counting) | ✅ |
| API: quote, order evaluate, catalog, decision-table CRUD/execute, rule-definitions CRUD/versions, executions, health, Swagger | ✅ |
| PDF: invoice, quotation, decision-report (trace table), tenant branding | ✅ |
| Tests: rule + decision-table unit tests (Testing package assertions), API + PDF integration | ✅ |
| Docker + Compose, demo seed, README | ✅ |

## Phase 2 — Studio UX (BUILT 2026-12-21) + what remains

Built: **Muonroi Studio** (`/studio.html`) — drag-and-drop Workflow Designer
+ step-by-step mode (pricing/CRUD/campaign/blank templates, True/False
branches), a CRUD sandbox that runs published rules for real on
`/api/dynamic/{entity}`, campaign simulate/run (coupons + outbox, nothing
really sent), a band-based Report-Designer-style PDF Designer rendering real
PDFs, Vietnamese guidance for non-technical users + one-tap demos. License
activation via env (`MUONROI_LICENSE_JSON`/`MUONROI_LICENSE_PUBLIC_KEY`);
the commercial `RuleEngine.Runtime.Web` + `DecisionTable.Web` packages are
integrated conditionally (`MUONROI_ENABLE_LICENSED_WEB=true` + valid license
+ ApiKey). Not integrated: the npm UI rule-components (needs a frontend
activation JWT — now issued by `POST /api/ui/activation-token`, see the
UI-engine upgrade plan), `Pdf.Enterprise` (needs Governance.Enterprise +
quota/metering wiring). Per-component status: `GET /api/studio/capabilities`.

Remaining original phase-2 plan items:

1. **Dynamic rulesets via Muonroi.RuleEngine.Runtime**: replace/complement
   the promotion store with `AddRuleEngineStore` (file-backed, version +
   active + in-process hot-reload), a JSON ruleset dry-run endpoint, and a
   FEEL rule adapter for campaigns without deploys. Insertion point:
   `CouponPromotionRule` and the `rule-definitions` API keep their contract.
2. **Advanced decision tables**: DMN 1.3 + Excel import/export, overlap/gap
   report on upsert (the detector is already registered in DI), Collect hit
   policy for stacking promotions, full per-tenant tables (today: fallback
   to the default table).
3. **Real CEP**: `Muonroi.RuleEngine.CEP` for velocity/coupon-abuse/
   failed-payment patterns over real time windows, feeding events into the
   risk score instead of static signals.
4. **Observability**: OpenTelemetry (the engine already emits
   Activity/telemetry), `AddRuleEngineTracing` + a self-implemented
   `IRuleTraceStore` on SQLite/Postgres, per-tenant/decision dashboards.
5. **Advanced PDF**: Scriban templates (`Muonroi.Templating.Scriban`) so
   shops can edit templates, `[PdfTemplate]` typed renderer,
   DesignSystem.Default once the package reaches NuGet, multi-page invoices
   + trace appendix, digital signatures if needed (Enterprise — commercial).
6. **AuthZ + quota**: per-tenant API keys/JWT, the engine's quota tracker
   (concurrent/rule-evaluations) — note that registering governance
   activates the license guard.
7. **Postgres**: switch the EF provider; consider
   `AddMRuleEngineWithPostgres` (approval workflow + canary rollout + RLS)
   when real governance needs appear.

## Phase 3 — Automation + Agent/AI + Logging (BUILT 2026-12-21)

Built around "webhook + cron + HTTP node + per-step run history" to narrow
the gap with n8n, plus create-from-scratch, the Agent API/AI builder, and
Muonroi IMLog:

- `webhook-trigger` node (private per-workflow URL, optional secret, 256 KB
  cap), `schedule-trigger` (Vietnamese choices → 5-field cron, Asia/Bangkok
  timezone, 30-second hosted service, double-run prevention by recording the
  next run first), `http-request` (real calls, retry/timeout/
  continue-on-error, SSRF guard + per-hop redirect checks, `{{env:...}}` for
  secrets).
- Per-step run history `WorkflowRun`/`WorkflowStepRun` (webhook/schedule/
  manual/campaign/CRUD), Run history tab, latest 200 runs per workflow,
  secrets masked.
- Create from scratch: 3-step wizard, guided blank canvas, palette grouped
  by purpose + search, My Workflows (open/duplicate/rename/delete), shared
  validation pointing at the exact node/field.
- Agent API (`/api/agent/*`, `AgentApiKey`, manifest generated from
  `NodeCatalog`, draft-by-default + audit + rate limit) and the in-Studio AI
  builder (`AI_API_KEY`/`AI_BASE_URL`/`AI_MODEL`, validation + 1 repair round,
  never auto-publishes).
- Muonroi `IMLog<T>` logging + ECS console + masking + correlation ids + the
  in-Studio log viewer (500-line ring buffer). Emoji icons replaced with SVG
  line icons.
- Remaining limits: schedules need an awake server/single instance; DNS
  rebinding TOCTOU; no log shipping/long-term storage yet; no loop/merge/
  sub-workflow/expression editor like n8n yet; no ready-made connectors
  (Slack/Gmail/Sheets) — the HTTP node is the workaround.

## Phase 4 — Advanced / evaluate separately

- Commercial `.Web` packages (Rule Studio UI, SignalR cross-node hot-reload)
  — only with a license; the current API is already conceptually compatible.
- `RuleEngine.NRules` for forward-chaining inference (product suggestions,
  bundle configuration).
- `RuleEngine.Proliferation` to auto-generate rules from scenarios — needs a
  maturity PoC.
- Redis notifier (`Caching.Redis`) when scaling to multiple nodes.
- Mediator pipeline (`Muonroi.Mediator`) wrapping the pricing use case as
  the system grows.

## Deliberate exclusions (and why)

| Item | Reason |
|---|---|
| `Muonroi.Rules` (old FEEL) | Deprecated; real FEEL lives in DecisionTable |
| DecisionTable.Web / Runtime.Web / Pdf.Enterprise | Commercial, need a license proof to start (Runtime.Web/DecisionTable.Web are now integrated behind the license flag; Pdf.Enterprise still excluded) |
| The library's EF decision-table store | Postgres/SqlServer only, internal DbContext, no SQLite |
| CollectSum/Min/Max/Count, OutputOrder hit policies | Enums exist but the executor does not implement them yet |
| Governance/license stack | Activates the premium gate; only registered with a valid license |

## Risks & open questions

- **README drift** (RESEARCH.md section 1): every new integration must read
  code/samples first.
- **Source-generator bug** (`Dependencies=[IMLog]`) and the **SDK 9
  requirement**: workaround + pin are in place, but watch for a library fix
  so the adapter can be dropped.
- The `3.0.0` packages are young: APIs may change; pin versions tightly and
  guard upgrades with tests.
- FEEL cells match by position: editing a table via the API must keep cell
  order = column order; the validator catches some of this, not all order
  mistakes.
- The PDF policy fails loud on CSS outside the supported subset: new
  templates must be render-tested for real, and remember the
  `AllowModernLayout` config depends on content root/env.

## Plan additions from the deep research

- **Licensing gate**: settle the posture with Muonroi before production (see
  RESEARCH.md section 6); the demo registers governance only with a valid
  license, so it runs pure OSS by default.
- **UI engine** (`muonroi-ui-engine`): the shared contract + activation +
  typed client SDK are now consumed by Studio (`@muonroi/ui-engine-contract`,
  `@muonroi/ui-engine-client`); see `docs/UI-ENGINE-UPGRADE-PLAN.md` for the
  roadmap and RESEARCH.md section 7 for the OSS/commercial surface analysis.
- **Authoring manifest** in Core (`IRuleAuthoringManifestProvider`) is the
  data contract for a phase-2 rule-builder UI: the current catalog endpoint
  is a compatible stepping stone.
- **Proliferation** (AI-generated rule test scenarios) is the most
  differentiating phase-2/3 candidate once the rules stabilize; prefer local
  Ollama for self-hosting over paid APIs.

## UI architecture — end-of-phase-1 decision (superseded in part)

- Originally: **manifest-driven own UI + adapter layer** (static wwwroot
  served by ASP.NET, no Node runtime in the container, fits Render Free
  512 MB). Still true at runtime: the frontend is built ahead of time
  (Docker Node stage / local `npm run build`) into static files; the
  container itself runs no Node.
- The server implements the Muonroi UI Engine OSS contract: manifest v2 +
  rules/bindings/graph catalogs (RESEARCH.md section 7), and now also the
  Phase 0 shared UI contract (`GET /api/ui/contract`) consumed through the
  published `@muonroi/ui-engine-contract`/`-client` packages. This is the
  real "adapts well" surface: ruleBindings/catalog descriptors match
  rules/dependencies/hook points.
- Not using `Muonroi.Ui.Engine.Mvc@0.1.0` (no DI/routes, net9-only, ~zero
  value) and not the React/Angular adapters (they only wrap commercial
  components). The framework-agnostic TypeScript core + thin adapters
  direction is tracked in `docs/UI-ENGINE-UPGRADE-PLAN.md`.
- With a license: lazy-load `@muonroi/ui-engine-rule-components` only on the
  decision-table/trace/flow screens via `componentRegistry.bundleUrl`,
  replacing the `decision-table`/`rule-trace-viewer`/`rule-result-panel`
  widgets with `mu-*` elements, plus adapter endpoints for their
  history/diff/trace queries; 15 MB bundle budget (gzip/brotli + cache). The
  frontend activation JWT they need is now minted by
  `POST /api/ui/activation-token`. Ask the author about a demo license
  before promising anything.
