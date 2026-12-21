# Rule Engine Depth Plan

Status: implemented in this batch unless a row says otherwise. This document is
the plan **and** the record of what was verified against the real
`muonroi-building-block` code (the clone at the time of writing, not the
READMEs — several READMEs describe APIs that do not exist, e.g.
`AddRuleEngineRuntime(...)`, `UsePostgresRuleSetStore(...)`,
`AddProliferationBrain(...)`, `CepWindowBuilder.For<T>(config).CorrelateBy(...)`
exists but `AddCepWeb(config)` needs EF config repositories).

All packages are consumed at **3.0.0** from NuGet, same as the rest of the app.

## 0. Verified building-block facts (read from source)

| Area | Real API | Friction found |
| --- | --- | --- |
| Dynamic rulesets | `Muonroi.RuleEngine.Runtime`: `AddRuleEngineStore(config, configure, configureControlPlane)`, `RulesEngineService` (save/activate/versions/validate/execute/dry-run), `FileRuleSetStore` (versioned files + optional HMAC signature), `RuleSetRuntimeCache`, `InMemoryRuleSetChangeNotifier`, `RuleGraphParser` (flow-graph JSON: node types `feel`/`condition`/`action`/`decision-table`/`sub-flow`/`liquid`/`connector`, branch kinds `always`/`on-false`/`on-error`) | No `AddRuleEngineRuntime` builder. Approval + canary implementations (`RuleSetApprovalService`, `CanaryRolloutService`) live only in `Muonroi.RuleEngine.EntityFrameworkCore` and require the Postgres `RuleEngineDbContext` (own tables, no auto-migration). `RulesEngineService.EnsureRuleEngineFeature()` calls `ILicenseGuard.EnsureFeature(Premium.RuleEngine)` — with no guard registered it is a no-op. |
| Adapters | `JavaScriptRuleAdapter<T>` (Jint sandbox), `FeelRuleAdapter<T>`, `LiquidRuleAdapter<T>` (needs `ITemplateEngine`; `Muonroi.Templating.Scriban.AddScribanTemplating()` provides it), `DecisionTableRuleAdapter<T>`, `SubFlowRuleAdapter<T>` (store-agnostic via `RulesEngineService.ExecuteSubFlowAsync`), `ConnectorRuleAdapter<T>` (needs `IConnectorRegistry`) | Adapters are generic over a context type and take an `IContextProjector<T>`; the demo record is a dictionary, so the demo supplies a dictionary projector + `FactBagRuleContext`. |
| Decision tables | `HitPolicy` = First, Unique, Collect, Priority, OutputOrder, CollectSum, CollectMin, CollectMax, CollectCount | **Executor bug**: `DecisionTableExecutor.SelectByHitPolicy` only implements First/Unique/Collect/Priority; OutputOrder and all Collect* policies silently fall through to `[matches[0]]` (First). Priority = lowest `Row.Order` (same row First would pick, because rows are pre-sorted by Order) — there is no DMN output-priority list. Unique throws via `MGuard.State` instead of returning a typed error. Cells are matched **positionally** by index, not by `ColumnId`. |
| CEP | `Muonroi.RuleEngine.CEP`: `CepEngine<T>(window, WindowType.Sliding/Tumbling, ttl)`, `AddEvent(key, value, timestamp, configId, tenantId)` returns the active window; `CepWindowBuilder` fluent config | Tenant id is only a telemetry tag — window state is keyed by the correlation key alone, so callers must prefix the key with the tenant. `AddCepWeb` pulls EF repositories (SqlServer/Postgres) — not used; the engine itself is dependency-light. |
| Proliferation | `SyntheticScenarioGenerator.Generate(seed, RuleSetSchema, ProliferationContext)` and `ChaosScenarioGenerator` are deterministic and need **no AI key**; `RuleSetSchemaExtractor.Extract(json, kind)`; `DecisionTableHitPolicyAnalyzer`, `FeelBoundaryExtractor` | The AI brains (Claude/OpenAI/Ollama) need provider keys the demo does not have; `AddMProliferationEngine` registers the full worker/store stack. The demo uses the deterministic generators directly. |
| Licensed web | `Muonroi.RuleEngine.Runtime.Web`: `AddRuleEngineRuntimeWeb(config)` + `MapRuleEngineRuntimeWeb()` (controllers under `api/v1/rule-engine/...`, tracing endpoints, `/hubs/ruleset-changes`); `Muonroi.RuleEngine.DecisionTable.Web`: `AddDecisionTableWeb()` (`api/v1/decision-tables/...`). Both call `RequireMinimumTierFromProof(Licensed, ...)` and their controllers are `[Authorize]` | Runtime.Web internally calls `AddRuleEngineStore(configuration)` again (TryAdd-based, so a prior registration wins) and registers a development auth handler. DecisionTable.Web uses whatever `IDecisionTableStore` is registered; the demo replaces it with a DB-backed store (§4) so it sees Studio tables. |
| Caching | `Muonroi.Caching.Abstractions.IMCacheService`; `Muonroi.Caching.Memory.AddMultiLevelCaching` (different interface: `IMultiLevelCacheService`); `Muonroi.Caching.Redis.AddRedis(config, RedisConfigs)` registers `RedisCacheService : IMCacheService` + `IDistributedCache` | **Gap**: the only `IMCacheService` implementation in the ecosystem is Redis. Anything needing `IMCacheService` (AuthZ evaluator) forces Redis or a custom adapter. `AddRedis` throws without a Licensed+ proof (`EnsureFeatureOrThrow(Premium.DistributedCache)`) and `ConnectionMultiplexer.Connect` is lazy via factory but `AbortOnConnectFail` defaults matter. |
| Quota / billing | Already adopted: `Muonroi.Quota.Abstractions` tracker/store + `Muonroi.Billing.Abstractions` record-only provider (see `BillingService`) | In-memory quota counters never decay; engine throttling limits must stay unlimited (documented in `BillingService.SyncQuotaAsync`). |
| Testing | `Muonroi.RuleEngine.Testing`: `MRuleTestBuilder`, `MFactBagAssertions`, `MRuleOrchestratorSpy` (already referenced, lightly used) | No golden/snapshot helper — the demo adds its own golden-file comparison on top. |
| AuthZ | `Muonroi.AuthZ.AddMAuthorizationRuleEngine()` registers `IAuthorizationPolicyEvaluator` (rule-driven, `IRule<AuthorizationRuleContext>`) + ASP.NET handler + row-security filter. No `MDbContext`/Guid-key requirement in the current code (older notes said otherwise) | The evaluator **requires `IMCacheService`** (see caching gap) and caches by `userId:resource:action` only — tenant and claims are not in the key, so two tenants sharing a user id would share a cached decision for 1 minute. Commercial package (`IsCommercialPackage`). |

## 1. Runtime dynamic rulesets (dual-run + real adapters)

Full migration of Studio graph execution to the Runtime flow-graph dispatch is
**not** done in one step: the Studio graph has node types the Runtime parser
does not know (http-request, loop/merge, generatePdf, notification, pricing
nodes), branch kinds differ (`true`/`false` vs `on-false`/`always`), and
side-effect semantics (outbox, vault, SSRF guard) live in the demo engine.
Migrating blindly would silently skip unknown nodes (the parser filters to its
executable types). Instead:

- **New Studio node types executed through real Runtime adapters**
  (`Services/RuntimeNodeExecutor.cs`):
  - `code` — JavaScript expression in the Jint sandbox
    (`JavaScriptRuleAdapter`), truthy/falsy branch ports, output field writes.
  - `liquid` — Scriban/Liquid template (`LiquidRuleAdapter` +
    `AddScribanTemplating`), rendered text written to a fact.
  - `feel` — FEEL boolean expression (`FeelRuleAdapter`), branch ports.
  - `cepCheck` — see §3.
- **Graph compiler + dual-run/shadow** (`Services/RuleDepthService.cs`):
  compiles the eligible subset of a Studio graph (condition/segment →
  FEEL, code → JavaScript, liquid, decisionTable, subWorkflow → sub-flow)
  into Runtime flow-graph JSON, publishes it as a versioned ruleset through
  `RulesEngineService` + `FileRuleSetStore` (HMAC-signed, signature required),
  and shadow-executes it against the same facts, diffing the resulting
  FactBag against the demo engine record. `POST /api/rule-depth/shadow-run`.
- **Hot-reload**: publish/activate/rollback go through
  `RulesEngineService`, which notifies `IRuleSetChangeNotifier` and the
  runtime cache invalidates; the next execute picks the new version without a
  restart (covered by tests).
- **Version / approval / canary / signing**:
  - Signing: `HmacSha256RuleSetSigner` with a key derived from server config
    (`RuleStore:SigningKey`, else derived from `ApiKey`); `RequireSignature=true`
    so tampered files fail to load.
  - Approval: maker-checker state kept in the demo DB
    (`RuleSetControlRecords`) because the package implementation needs the
    Postgres `RuleEngineDbContext`; the demo implements the same lifecycle
    (draft → pending → approved/rejected → active) over the store-agnostic
    `IRuleSetStore`. Migrating to `RuleSetApprovalService` is a store swap.
  - Canary: demo implements `ICanaryRolloutService` (the building-block
    interface) over the same table — tenant-targeted canary version wins over
    the active version at execute time, mirroring
    `RulesEngineService.LoadWorkflowJsonAsync`. Percentage rollout uses a
    deterministic SHA-256 bucket of workflow+tenant in the demo adapter —
    note the package's own `PercentageRuleActivationStrategy` is random per
    call, which would flip a tenant between versions between executions;
    deterministic bucketing is the upstream recommendation.
- **Control plane API** (`/api/rule-depth/rulesets/...`): publish, versions,
  activate/rollback, submit/approve/reject, canary start/promote/rollback,
  validate, execute, export. Session (Admin) or ApiKey protected; mutations
  audited. Minimal Studio panel in the admin area (publish/rollback/canary).

Remaining for full migration: http/loop/merge/pdf/notification/pricing node
parity in the Runtime parser (upstream), branch-kind mapping, and moving the
ruleset store to Postgres (`AddMRuleEngineWithPostgres`) once its tables are
provisioned by migrations in the demo DB.

## 2. Decision-table hit policies

- Seed tables (default tenant, idempotent upsert on startup):
  `promotion-stacking` (CollectSum), `risk-flags` (Collect),
  `shipping-priority` (Priority), `coupon-unique` (Unique).
- Studio `decisionTable` node gains a `hitPolicy` override field with friendly
  Vietnamese labels (all 9 policies); empty = use the table's policy.
- **Workaround for the executor bug**: `Services/HitPolicyExecutor.cs` wraps
  `IDecisionTableExecutor`. For OutputOrder/Collect* it re-executes a cloned
  table as Collect (real executor matching/FEEL), then aggregates numeric
  outputs itself (sum/min/max/count) and reports matched rows. Unique's
  `MGuard` throw is translated into a friendly Vietnamese error. Priority is
  documented as lowest-Order (package semantics).
- Admin execute endpoint returns the same aggregated shape.
- Tests pin the real package behaviour (including the bug) so an upstream fix
  is detected: if the executor starts honouring CollectSum, the workaround
  test fails loudly and the wrapper can be deleted.

## 3. CEP + Proliferation

- `Services/CepAbuseService.cs` on `CepEngine<T>` sliding windows, tenant-
  prefixed correlation keys:
  - coupon abuse: ≥5 coupon attempts / customer / 10 min → flagged;
  - order burst: ≥8 orders / customer / 5 min → flagged.
  `POST /api/rule-depth/cep/events`, `GET /api/rule-depth/cep/status`.
  Studio node `cepCheck` records the current event and branches Đúng/Sai on
  the flag; facts `cepCount`, `cepFlagged`, `cepWindowMinutes`.
  Demo template “Chống lạm dụng coupon (CEP)”.
- Proliferation (deterministic, no AI key): `POST /api/rule-depth/proliferate`
  extracts the schema from a published ruleset (`RuleSetSchemaExtractor`),
  generates boundary scenarios (`SyntheticScenarioGenerator` +
  `ChaosScenarioGenerator`), and dry-runs each through the Runtime
  (`RulesEngineService.DryRunAsync`), returning pass/fail per scenario.
  AI brains remain opt-in upstream (need provider keys) — not wired.

## 4. Licensed web surfaces live

`MUONROI_ENABLE_LICENSED_WEB=true` on the demo host (license already
Enterprise). Endpoints stay `[Authorize]` on the ApiKey scheme (401 without
`X-Api-Key`); the demo session cookie does not authenticate them (documented —
they are operator/API surfaces, not Studio surfaces). Verified live:
rulesets list, decision-tables list, 401 unauthenticated.

Decision-table storage is unified: a DB-backed `IDecisionTableStore`
(`Services/DbDecisionTableStore.cs`, cached via `IMCacheService`) replaces
the package in-memory registration, so Studio nodes, the Runtime
decision-table adapter and DecisionTable.Web controllers all see the same
tables. A decorating `IDecisionTableExecutor`
(`HitPolicyDecisionTableExecutor`) likewise applies the §2 aggregation
workaround to every package consumer, not only Studio call sites.

## 5. Caching, quota/metering, control plane

- `AddMultiLevelCaching` (memory) always; `AddRedis` only when
  `RedisConfigs:Enable=true` + host/port configured **and** license active
  (the package throws otherwise). Demo host: Redis on the host loopback,
  reached from the container via `host.docker.internal`.
- In-memory `IMCacheService` adapter (`Services/InMemoryMCacheService.cs`)
  registered when Redis is off — this is also what unblocks AuthZ (§7).
- Decision-table lookups in the Studio engine go through `IMCacheService`
  (tenant+table key, short TTL, invalidated on upsert).
- Metering: rule-depth publish/execute/shadow/proliferation write
  `WorkflowRun` rows (TriggerType `ruleset-*` / `proliferation`) into the
  same source of truth billing reads, so runs-this-month, quota sync and
  usage aggregation include Runtime executions; plan quota checks reuse
  `BillingService.CheckAsync`. Execution is never blocked by metering.
- Control plane: §1 API + Studio admin panel.

## 6. Testing package + golden snapshots + CI

- `GoldenRuleTests`: pricing pipeline and hit-policy outputs compared against
  committed golden JSON (`backend/tests/.../Golden/*.json`), executed through
  `MRuleTestBuilder`/`MFactBagAssertions` where a rule context exists.
- `.github/workflows/ci.yml`: frontend check/build + `dotnet test` on push/PR
  (the repo had no CI).

## 7. AuthZ migration (seam + shadow)

- `Muonroi.AuthZ` adopted: `AddMAuthorizationRuleEngine()` +
  `StudioPermissionRule : IRule<AuthorizationRuleContext>` encoding the demo
  permission model (role + explicit permissions + host flag as claims).
- `POST /api/rule-depth/authz/evaluate` runs the AuthZ evaluator for the
  signed-in user and shadow-compares with `Permissions.For(...)`; mismatches
  are reported, the existing gate stays authoritative.
- Migration steps to make AuthZ authoritative:
  1. Keep claims issuance as-is (session → `AuthorizationRuleContext` adapter
     already exists in `Services/AuthzShadowService.cs`).
  2. Replace the Program.cs mutation gate's permission check with
     `IAuthorizationPolicyEvaluator.EvaluateAsync` behind a config flag.
  3. Fix/avoid the evaluator cache-key gap (tenant+claims) — either upstream
     fix or keep the in-memory cache TTL at 1 minute and include tenant in
     `UserId` (`tenant:user`) as the demo adapter does.
  4. Move permission definitions from `Permissions.cs` into versioned
     rulesets (Runtime store) so they hot-reload via
     `AddMAuthorizationHotReload`.
  5. Add row-security (`IRuleRowFilter<T>`) to tenant-scoped queries and drop
     the hand-written tenant filters.

## Upstream feedback (building-block)

1. `DecisionTableExecutor` silently treats OutputOrder/Collect* as First.
2. Priority has no output-priority list (DMN semantics missing).
3. Unique throws instead of a typed result.
4. `IMCacheService` has no in-memory implementation; AuthZ depends on it.
5. AuthZ decision cache key omits tenant/claims.
6. CEP tenant id is telemetry-only; state keying is caller's problem.
7. Approval/canary only exist on the Postgres EF store; no store-agnostic
   implementation for the file store.
8. READMEs for Runtime/Proliferation/CEP describe non-existent APIs.
9. DecisionTable.Web store is disconnected from DecisionTable persistence
   used by apps (in-memory only by default).


## Verified friction (this batch)

- Scriban templating lowercases whole fact names
  (`ScribanFactBagScriptObject.NormalizeKey`): `finalDiscount` is only
  reachable as `{{ finaldiscount }}` in Liquid templates. Studio help text
  documents this; upstream should preserve camelCase like dotted leaf keys do.
- `DecisionTableExecutor` Collect*/OutputOrder fall-through (§2) also
  affected the Runtime decision-table adapter until the decorating executor
  was registered in DI.
- Approval governance caveat: the file store auto-activates a newly saved
  version; when a publish requires approval and a previous active version
  exists, the demo re-activates the previous version. With no previous
  active version, a pending version is technically loadable through
  Runtime.Web directly — governance is enforced on the demo control-plane
  API, not inside the store. Upstream: a store-level "not yet approved"
  state would close this.
- `AddMAuthorizationRuleEngine` registers `IAuthorizationPolicyEvaluator`
  as Singleton while it consumes the scoped
  `IMRuleOrchestrator<AuthorizationRuleContext>`; DI validation fails in
  Development/tests. Demo re-registers it scoped; upstream should fix the
  lifetime.
- `AddRedis` registers `RedisCacheService` which requires
  `ITenantContext`, but nothing registers it — enabling Redis 500s every
  request resolving `IMCacheService`. Demo adds an ambient adapter;
  upstream `AddRedis` should TryAdd a default tenant context.
