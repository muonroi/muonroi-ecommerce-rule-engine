# Research: Muonroi Building Block — Rule Engine & PDF Engine

> Scope: cloned `muonroi/muonroi-building-block` at commit `3a620cd`, checked
> against the real code (not just the README) + the published NuGet `3.0.0`
> packages. Every claim below is backed by code/samples or by this project's
> own build/run experience.

## 1. The big picture

Muonroi is an "open-core" .NET ecosystem: an OSS core (Apache 2.0) with the
rule engine, decision tables, governance, tenancy, observability, PDF
engine… and commercial packages (`IsCommercialPackage=true`, requiring a
license activation proof) on top of the OSS core. See `OSS-BOUNDARY.md` and
`COMMERCIAL-EDITIONS.md` in the upstream repo.

**The most important warning: README drift.** Many API names in the README do
not exist in the code, e.g.:

| README says | Real code |
|---|---|
| `AddDecisionTableExecution()`, `AddFullFeelEvaluator()`, `AddInMemoryDecisionTableStore()` | `AddDecisionTableEngine(options?)` |
| `AddDecisionTableWebEndpoints()` / `MapDecisionTableEndpoints()` | `AddDecisionTableWeb(...)` + `app.MapControllers()` (commercial) |
| `AddRuleEngineRuntime(o => o.UsePostgresRuleSetStore(...))` | `AddRuleEngineStore(configuration)` (file-backed) |
| `AddRuleEngineRuntimeWeb()` / hub `/hubs/rule-set-change` | `AddRuleEngineRuntimeWeb(configuration)` / hub `/hubs/ruleset-changes` (commercial) |
| Hit policies: Unique/Any/First/All/Collect/RuleOrder | Real enum: `First, Unique, Collect, Priority, OutputOrder, CollectSum/Min/Max/Count` — and the executor implements only 4/9 |

Practical conclusion: **always read code/samples, never trust the README**
when integrating.

## 2. Feature map by package

### 2.1 Muonroi.RuleEngine.Abstractions (OSS)
- `IRule<TContext>`: `Code`, `Order` (priority), `DependsOn` (rule codes that
  run first), `HookPoint`, `Type`, `EvaluateAsync(ctx, FactBag, ct) ->
  RuleResult`, `ExecuteAsync`.
- `FactBag`: shared fact store between rules (`Set/Get<T>/TryGet/AsReadOnly`,
  indexer). `Get<T>` returns `default` when missing/wrong type — convenient
  but easily swallows fact-name typos.
- `RuleResult.Passed()/Success()/Failure(params string[])`.
- `ExecutionMode`: `AllOrNothing` (stop at first error), `BestEffort` (run
  everything, collect errors), `CompensateOnFailure` (roll back
  `ICompensatableRule` in reverse order).
- `OrchestratorResult`: `IsSuccess, Facts, RuleResults (by Code), Errors,
  CompensationErrors`.
- `IHookHandler<TContext>` (BeforeRule/AfterRule/Error),
  `IRuleEventListener<TContext>` (matched/fired + fact changes),
  `[RuleGroup]`, `[TenantRuleGroup]`, `[MExtractAsRule]`.

### 2.2 Muonroi.RuleEngine.Core (OSS) — the heart
- `RuleOrchestrator<TContext>`: topo-sort by `DependsOn` + `Order`, cycle
  detection, hooks, tracing (Activity/telemetry), per-tenant quota (if
  registered), license guard (no-op if governance is not registered).
- `ExecuteAsync` **throws when a rule fails**;
  `ExecuteWithResultAsync(ctx, mode, ...)` returns a structured result — use
  this for APIs that need trace/reasons.
- DI: `AddRuleEngine<TContext>()` (alias of `AddMRuleEngine<TContext>`),
  `AddRulesFromAssemblies(...)` scans assemblies with Scrutor, registering
  scoped `IRule<>`/`IHookHandler<>` plus a keyed orchestrator per
  `RuleGroup`. Rules get normal constructor injection.
- Also `MRuleEngineBuilder`, workflow runner/router, `AuditTrailHook`,
  `RuleAuditLogger`.

### 2.3 Muonroi.RuleEngine.SourceGenerators (OSS) — powerful but buggy
- `[MExtractAsRule("CODE", Order=, DependsOn=[...])]` on a plain method →
  the generator emits `CODERule : IRule<TContext>`, the return value lands in
  `FactBag["CODE:result"]`; `AddGeneratedRules()` is also generated.
- **Verified bug (3.0.0):** the generated class declares
  `Dependencies => [typeof(IMLog<CODERule>)]` (its own constructor
  dependency), while `RuleOrchestrator.Order()` treats `Dependencies` as
  *rule dependencies by Type* → throws `RuleDependency: IMLog`. So generated
  rules **cannot run under the orchestrator** as registered. This project
  wraps them in an adapter (`GeneratedRuleAdapter`) delegating to the
  generated logic with fixed metadata.
- **SDK requirement:** the analyzer is built against Roslyn 4.13; the .NET 8
  SDK (compiler 4.11) silently skips the generator (only warning CS9057) →
  rules vanish and the orchestrator fails on missing dependencies. Building
  needs the **.NET 9 SDK or newer** (the app still targets net8.0). The
  project pins this with `global.json` + the Docker `sdk:9.0` build image.
- The bundled analyzers (CodeStandards `MBB*`, rule-gen `MRG005`) are noisy:
  `MRG005` reports DependsOn targets not found because the generator only
  sees extracted rules, not hand-written ones. The project suppresses
  selectively and documents why in the csproj.

### 2.4 Muonroi.RuleEngine.DecisionTable (OSS) — DMN/FEEL
- Model `DecisionTable` (Id, Name, HitPolicy, Input/OutputColumns, Rows,
  Version, TenantId); cells are FEEL expression strings (`>= 1000`, `"vip"`,
  `-` wildcard).
- `IDecisionTableExecutor.ExecuteAsync(table, inputs) -> {Matched, Outputs,
  MatchedRowIds, EvaluationTime}`.
- Real DI: `AddDecisionTableEngine(options?)` registers the executor,
  `FullFeelCellEvaluator` (full FEEL, simplified fallback), the validator,
  overlap/gap/redundancy detectors, the differ, JSON/XML/Excel converters,
  DMN 1.3 import/export (static `DmnImporter/DmnExporter`), and
  `DecisionTableToRuleConverter` (table → `IRule<TContext>`).
- Store: no DB configured → `InMemoryDecisionTableStore` (versioning +
  audit); Postgres/SqlServer connection string → the internal EF store.
  **There is no SQLite path** (internal DbContext) → the app persists table
  JSON into SQLite itself and feeds the executor, or implements
  `IDecisionTableStore` itself (public, complete interface).
- Traps: cells match **by position index**, `ColumnId` is ignored — cell
  order must match column order; input lookup is by `column.Name` using the
  passed dictionary's comparer (use `OrdinalIgnoreCase`); `Unique` throws
  when >1 row matches; 5/9 hit policies (OutputOrder/CollectSum/Min/Max/
  Count) are unimplemented and silently take the first row.

### 2.5 Muonroi.Rules / FEEL — deprecated
- The `Muonroi.Rules` package is deprecated with `[Obsolete]` types; the real
  FEEL evaluator lives in `Muonroi.RuleEngine.DecisionTable.Feel` (static
  `FeelEvaluator.Evaluate/EvaluateValue`). The `Quickstart.DecisionTable`
  sample still calls the old package's `AddFeelWeb()` — do not copy it.

### 2.6 Muonroi.RuleEngine.Runtime (OSS) — dynamic rules
- `AddRuleEngineStore(configuration)`: **file-backed** JSON rulesets (zero
  DB), `v{n}.json` versions + `active.txt` per tenant/workflow, in-memory
  cache, in-process hot-reload (save/activate → invalidate cache → the next
  run uses the new version).
- `RulesEngineService`: `SaveRuleSetAsync/SetActiveVersionAsync/
  ValidateRuleSetAsync/ExecuteWithResultAsync<TContext>(workflow, ctx)/
  DryRunAsync`. Ruleset formats: Microsoft RulesEngine `Workflow[]`,
  code-workflow, or flow-graph JSON.
- Adapters turn FEEL/decision-table/JS(Jint)/Liquid/connector/sub-flow into
  `IRule<TContext>`.
- Traps: a nonexistent workflow returns empty success silently; disabling the
  runtime cache registers a factory returning `null!`; every method passes
  the license guard (no-op if governance is not registered).
- The Postgres variant lives in `Muonroi.RuleEngine.EntityFrameworkCore`
  (`AddMRuleEngineWithPostgres`, approval workflow, canary rollout,
  per-tenant RLS) — Postgres-only + premium feature check, no SQLite.

### 2.7 The .Web packages — commercial
- `Muonroi.RuleEngine.DecisionTable.Web` and
  `Muonroi.RuleEngine.Runtime.Web`: `IsCommercialPackage=true`, calling
  `RequireMinimumTierFromProof(LicenseTier.Licensed, ...)` → **throw at
  startup without a license proof**. They ship CRUD/execute/versions/audit
  controllers, a Razor editor, and a SignalR cross-node hot-reload hub.
  Phase 1 did not depend on them (thin own controllers over the OSS
  services); they are now integrated conditionally behind
  `MUONROI_ENABLE_LICENSED_WEB=true` + a valid license + ApiKey.

### 2.8 Muonroi.AspNetCore.RuleEngine, CEP, NRules, Proliferation, Caching.Redis
- `AspNetCore.RuleEngine`: ASP.NET Core controller/extension/telemetry
  integration for the engine.
- `RuleEngine.CEP`: complex event processing (windows, patterns) — needs an
  event-stream infrastructure; phase 1 simulated velocity signals in a plain
  rule, CEP is for phase 2/3.
- `RuleEngine.NRules`: NRules adapter (forward-chaining) for multi-round
  inference problems.
- `RuleEngine.Proliferation` (+Persistence): generates/expands rules via a
  "brain"/scenarios — an advanced direction needing its own maturity and
  operating-cost evaluation.
- `Caching.Redis/RuleEngine`: ruleset-change notifier over Redis for
  cross-node hot-reload (must be wired manually, never auto-selected).
  Single-node does not need it.
- Tenancy/Governance/Observability: tenant context, quota, license guard,
  OpenTelemetry — touching the engine via `TenantId` in the context, the
  quota tracker, the tracer. Registering governance activates the license
  guard on premium paths — think carefully before enabling.

### 2.9 Muonroi.RuleEngine.Testing (OSS)
- `MRuleTestBuilder<TContext>` (ForRule/ForOrchestrator),
  `MRuleOrchestratorSpy`, `MFactBagAssertions`
  (`facts.MShould().Contain(key, value)`).
- Limit: the builder requires `TContext : class, new()` — a context with
  `required` members like this project's cannot be used directly; phase 1
  used `MFactBagAssertions` + integration tests via `WebApplicationFactory`.

## 3. PDF Engine

### 3.1 Packages
- `Muonroi.Pdf` (engine), `Muonroi.Pdf.Abstractions` (API/options),
  `Muonroi.Pdf.Governance` (policy), `Muonroi.Pdf.DesignSystem.Default`
  (system templates — **not on NuGet** when checked),
  `Muonroi.Pdf.SourceGenerators` (`[PdfTemplate]` typed renderer),
  `Muonroi.Templating.Scriban` (Scriban templates + FactBag),
  `Muonroi.Pdf.Enterprise` (commercial — not depended on in phase 1).

### 3.2 Real API (from the `Muonroi.Pdf.Samples` sample)
```csharp
builder.Services.AddPdf(builder.Configuration);          // Muonroi.Pdf.Extensions
IMPdfService pdf;                                        // Muonroi.Pdf.Abstractions
PdfRenderResult r = await pdf.RenderAsync(html, stream, new PdfRenderOptions {
    PageSize = PdfPageSize.A4, Margins = PdfMargins.Uniform(15),
    Header = new PdfHeaderFooter(CenterHtml: "...", RightHtml: "Page counter(page)/counter(pages)"),
    Footer = new PdfHeaderFooter(CenterHtml: "..."),
    TemplateId = "invoice"
});
// r.PageCount, r.ByteCount, ...
```
- Pure-managed HTML→PDF: no browser, no native binary; Liberation fonts are
  bundled.
- Governance policy fails loud: CSS outside the supported subset (e.g.
  `position:fixed`, `display:flex` before enabling) → `PdfPolicyException`
  with the violation list.
- `PdfConfigs:Policy:AllowModernLayout=true` enables real Flexbox (Grid is
  still blocked by the legacy policy per code comments, even though a sample
  has a grid scenario).
- **Content-root trap:** config is read from `appsettings.json` relative to
  the content root; running the DLL from another directory loses the config
  → flex gets blocked. Run via `dotnet run --project ...` or set env
  `PdfConfigs__Policy__AllowModernLayout=true`.
- This project's invoice/quotation/report templates are hand-written against
  the supported subset (tables, float, flex headers, header/footer + page
  counter), escape all user data, and brand per tenant (shop name + color).
  Why not DesignSystem.Default: the package is not on NuGet; re-evaluate
  when it publishes.

## 4. Samples worth learning from / avoiding
- Learn: `Quickstart.RuleEngine` (minimal wiring), `RuleSourceGen` (the
  source-gen idea, though runtime hits the bug in 2.3), `Muonroi.Pdf.Samples`
  (8 working PDF scenarios), `LoanApproval`/`FraudDetection` (domain rules),
  `MultiTenantSaaS` (tenancy).
- Avoid copying verbatim: `Quickstart.DecisionTable` (Postgres + commercial
  Web package + deprecated `AddFeelWeb()`), stub samples registering nothing.

## 5. Verified versions & compatibility
- NuGet: `Muonroi.RuleEngine.Core/Abstractions/DecisionTable/Testing/
  SourceGenerators`, `Muonroi.Pdf`, `Muonroi.Pdf.Governance`,
  `Muonroi.RuleEngine.Runtime` all have aligned `3.0.0` releases. The project
  uses PackageReference 3.0.0 (standalone, no clone needed).
- Transitives pull EF Core Sqlite `>= 8.0.24` → the project must pin EF Core
  8.0.24 (pinning lower causes an NU1605 downgrade error).
- Build SDK: .NET 9.0.321 (required by the source generator), target
  `net8.0`, runtime ASP.NET Core 8.0.34.

## 6. Deep-research additions (per-package code checks)

### Licensing — decide before production
- "OSS" does not mean "ungated": some Apache packages call
  `EnsureFeatureOrThrow(FreeTierFeatures.Premium.*)` (rule-engine,
  multi-tenant, distributed-cache, audit-trail…) and throw without a
  `LicenseState`. `COMMERCIAL-EDITIONS.md` puts `rule-engine` in a paid tier.
- This project registers governance/the license guard **only with a valid
  license**, so the nullable-guard paths (orchestrator, Runtime service) run
  as pure OSS for demo/learning by default. Confirm the terms with Muonroi
  before commercial use — that is a legal/licensing question, not a
  technical one. Never forge a `LicenseState` for production.
- `OSS-BOUNDARY.md` does not list every package (AspNetCore.RuleEngine,
  RuleEngine.EntityFrameworkCore, Runtime, Proliferation…) — Apache by
  default per build props, but confirm before depending long-term.

### Core — additional traps
- `IMRuleOrchestrator<T>` is a "dead" contract: Core does not implement it
  and DI does not register it. Inject the concrete `RuleOrchestrator<T>` like
  the samples.
- The Hybrid router is a random A/B coin flip and Shadow returns an empty
  FactBag — do not use them for real pricing without reading carefully. The
  workflow runner goes through the throwing `ExecuteAsync` path.
- Hook/listener exceptions are swallowed (only logged); BeforeRule receives a
  dummy Passed result.
- The `[RuleGroup]` keyed orchestrator probably does not isolate rules as
  advertised (the keyed orchestrator still injects unkeyed
  `IEnumerable<IRule<T>>`) — this project uses tenant settings in the context
  instead of tenant rule groups.
- The authoring manifest (`IRuleAuthoringManifestProvider`,
  `[MRuleCatalogEntry]`, fact schema) is the bridge to a rule-builder UI —
  used in the advanced UI phase.

### Supporting packages — include/defer/exclude conclusions
| Package | Conclusion | Short reason |
|---|---|---|
| AspNetCore.RuleEngine | Defer | Auto-CRUD + in-memory UI ordering, not an evaluate API |
| RuleEngine.EntityFrameworkCore | Phase 2 (Postgres) | Control-plane persistence/approval/canary/RLS; Postgres-only + license gate; no execution-history entity |
| RuleEngine.CEP | Phase 2 | Clean in-memory windows, no gate, but single-node and does not trigger rules by itself |
| RuleEngine.NRules | **Exclude** | Vendor-frozen `[FROZEN]`, DI `[Obsolete]` |
| Proliferation (+Persistence) | Phase 2/3 | AI-generated rule test scenarios (Ollama/OpenAI/Claude), 308 tests; needs LLM infra + license confirmation |
| Caching.Redis (RuleEngine) | Defer | Commercial + distributed-cache gate; single-node uses the in-memory notifier |
| Observability | Defer | OSS but gates audit-trail at startup; phase 1 used the trace hook + plain logs, phase 2 wires OpenTelemetry manually with the `Muonroi.RuleEngine` source/meter |

### PDF — important corrections
- There is exactly one DI entry point, `AddPdf(IConfiguration)`; no
  `AddMPdfService`/`AddPdfGovernance`/`AddPdfDesignSystem` as the README
  claims. DesignSystem/Governance have no DI extensions.
- Per-call overrides in `PdfRenderOptions` (`Policy`, `FontResolver`,
  `ResourceResolver`, `UserStyleSheet`, `DefaultEncoding`, `CorrelationId`)
  are **silently ignored by the implementation** — to change policy,
  pre-register `IPdfCssPolicy` before `AddPdf` (TryAdd contract).
- `PdfRenderResult.TemplateHash` is always empty; `RenderMultiPageAsync`
  ignores header/footer.
- `Muonroi.Pdf.DesignSystem.Default` and `Muonroi.Pdf.SourceGenerators` have
  `IsPackable=false` in the repo (not published from that state; NuGet checks
  also found no DesignSystem) — using them means ProjectReference. The
  invoice/receipt/report templates hydrate via manual `{{Token}}` replacement
  + hand-built line-item HTML; **do not hydrate with Scriban** (keys get
  lowercased → empty renders).
- The `[PdfTemplate]` source generator: flat `{{Property}}` tokens, no HTML
  escaping, a missing template file → silently empty HTML; its own sample
  renders a literal `{Model.Id}`. Not used in phase 1; hand-written templates
  with explicit escaping are safer.
- Scriban (`AddScribanTemplating`): variables must be lowercase, no
  auto-escape, re-parsed on every call. It is the phase-2 path for shops
  editing their own invoice templates.
- Effective limits: HTML max 2 MiB by policy (even though config allows
  8 MiB), images only as `data:` URI PNG/JPEG, no network/file fetching,
  bundled Liberation fonts (the repo has Vietnamese diacritic tests), no
  custom/thermal paper sizes.

## 7. Muonroi UI Engine (muonroi/muonroi-ui-engine) — researched 2026-12-21

Verified registry state at research time: npm had
`@muonroi/ui-engine-core@0.1.22`, `-react@0.1.25`, `-angular@0.1.22`,
`-primeng@0.1.22`, `-rule-components@0.1.29` (commercial, ~15.2 MB unpacked,
pulling Monaco/CodeMirror/xyflow/React/SignalR); NuGet
`Muonroi.Ui.Engine.Mvc` only had `0.1.0`. Public source (0.1.22) lagged npm
for react/rule-components — the shipped build could not be fully audited.

The OSS core's nature: a **manifest contract + headless runtime**, not a
component library: schema `mui.engine.v1|v2` (screens/slots/componentType/
actions/dataSources/ruleBindings/componentRegistry/authProfile), rendering a
*plan* rather than DOM, no custom elements/forms/tables/CSS. The React
adapter only wraps the commercial elements (`MuDecisionTableReact`,
`MuRuleFlowDesignerReact`…) + a nav model; there is no OSS React renderer.
The Angular adapter hard-depends on commercial packages. The MVC bridge is
very thin: no DI/routes/sample, v1 manifest POCOs + a tag helper, targeting
net9.0 — writing ~100 lines yourself is lower-risk.

All real widgets (23 Lit elements: decision-table, flow designer, trace
viewer, result panel, FEEL playground, CEP…) live in the commercial
`@muonroi/ui-engine-rule-components`, gated by an activationProof (feature
keys like `rule-components.decision-table`); without a license they render a
"License required" screen. This project never depends on or fakes activation.

**Phase-1 decision**: a hand-written manifest-driven UI (wwwroot, no Node
runtime, light for Render Free) + adapter layer, while the server emits the
real OSS contract: `GET /api/v1/auth/ui-engine/current` (manifest v2),
`/contract-info`, `/ui-engine/catalog/{rules,bindings,graph}`. Commercial
components are declared in `componentRegistry` with
`requiredTier: "Licensed"` and their customElementTags (`mu-decision-table`,
`mu-rule-trace-viewer`…) so that with a license only a lazy bundle load via
`bundleUrl` + widget-registration swap is needed, no layout changes. The
graph JSON (nodes/edges/metadata) and `apiBaseUrl` already align with the
flow designer.

### Update (UI-engine upgrade, 2026-12-21)

Following `docs/UI-ENGINE-UPGRADE-PLAN.md`, the repo now has a clean
backend/frontend split and Studio consumes the new framework-agnostic SDK
packages `@muonroi/ui-engine-contract` (`loadContract`: ETag-cached,
schema-validated `GET /api/ui/contract`) and `@muonroi/ui-engine-client`
(`createMuonroiClient`: contract, license/activation, workflows, runs, logs,
PDF templates, simulate/run-manual) at `^0.2.0`, built into `wwwroot/vendor`
with an importmap — still no bundler, no CDN, no Node at runtime. The
backend mints the short-lived frontend activation JWT itself
(`POST /api/ui/activation-token`), which is what the commercial
rule-components need.

One integration finding worth recording: the contract package's
`UiContract` schema requires `factRules`/`validationRules` as `string[]`
and `loadContract` validates the payload, while the backend originally
emitted structured `{code, severity, message:{vi,en}}` objects — so the
validated load would have thrown and Studio would have silently fallen back
to its built-in node definitions. The backend now emits the `string[]` form
plus the structured versions as `factRuleDetails`/`validationRuleDetails`
extras, and the contract test asserts both shapes.
