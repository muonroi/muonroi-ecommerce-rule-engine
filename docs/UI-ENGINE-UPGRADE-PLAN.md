# Plan: upgrading muonroi-ui-engine to adapt well to the BE (muonroi-building-block)

Written 2026-12-21. Context: the Studio demo (muonroi-ecommerce-rule-engine
repo) had to hand-build its canvas/palette/forms/history/logs in vanilla JS
because the OSS ui-engine provided no usable widgets, the BE↔FE contract was
not shared, and FE activation was disconnected from the BE license. This plan
draws directly on that demo's experience. Effort estimates are dev-weeks for
1 FE dev + part-time BE support.

## Current state (verified on the repos)

- OSS: `@muonroi/ui-engine-core` (manifest/headless runtime, ~1,250 lines of
  TS: contracts, catalog, runtime, validation, http, license), `-react`,
  `-angular`, `-primeng`, `Muonroi.Ui.Engine.Mvc`.
- Commercial: `-rule-components` (rule-flow, decision-table, feel,
  trace-viewer, cep, nrules, rule-test), `-rule-components-primeng`,
  `-signalr`, `-sync`.
- Services inside rule-components hand-fetch hard-coded default endpoints
  (`/api/v1/feel/evaluate`...); there is no shared typed client.
- The MVC bridge is thin; no one-line `AddMuonroiUiEngine()`
  (manifest/catalog/activation/SignalR) yet.
- FE activation needs its own JWT; the BE has verified the license but does
  not issue a token for the FE.
- Node catalog/config/validation are defined separately in BE, FE and the
  agent manifest → drift risk.

## Principles

0. **Framework-agnostic core:** ui-engine is a pure TypeScript core that
   adapts best to the BE and that any UI can use regardless of framework.
   Contract + client + state/logic have **zero framework dependencies** (no
   React/Angular/Vue), run in vanilla browsers + Node, ship ESM + CJS +
   types, and are tree-shakeable (`sideEffects: false`). The
   react/angular/primeng packages are only thin adapters wrapping the core.
   Phase 2 components follow **headless core logic + optional Web
   Components** so any framework can embed them, instead of writing each
   framework separately.
   **Decision 2026-12-21: develop a single TS core only; adapters are
   maintenance-only.** Package status: core/contract/client = active;
   react/angular = thin maintenance-only adapters; primeng +
   rule-components-primeng = maintenance / deprecation candidates;
   signalr/sync = logic folded into the core client; Mvc = BE host, tidied
   in Phase 4. No new features go into adapters during build rounds.
   (PrimeNG packages were subsequently deleted outright, no deprecation
   period.)
1. One source of truth: the contract schema is generated from the BE; FE +
   agent read the same thing.
2. OSS good enough to spread; commercial sells the advanced parts (realtime
   collaboration, AI, deep governance), not basics that make OSS useless.
3. Every phase has a verifiable demo on the real app
   (ecommerce-rule-engine) before it counts as done.
4. No breaking existing APIs: add new, deprecate gradually, clear semver.

---

## Phase 0 — Shared contract (foundation) · ~2 weeks

Goal: the BE declares a node once; FE/agent understand it automatically.

- Define `Muonroi.Ui.Contract` (JSON Schema + TS types + C# models): node
  types (input/output ports, True/False branch kinds), config fields (type,
  required, default, options, validation, i18n label/description), fact
  naming, graph schema, error codes.
- BE: `GET /api/ui/contract` generated from the existing NodeCatalog;
  versioned (`contractVersion`), ETag/cache; snapshot tests against drift.
- FE core: `loadContract(url)` → palette/forms/validation generated
  automatically; delete hand-written NODE_DEFS.
- Agent manifest shares the contract (replacing its separately generated
  nodes section).
- Acceptance: add a new node type in the BE → Studio shows the right palette
  + form with no FE change; contract tests run in CI in both repos.

Status (ecommerce-rule-engine demo, 2026-12-21):

- [x] BE: `GET /api/ui/contract` generated from NodeCatalog (26 nodes,
  True/False ports, vi/en config metadata, graph JSON Schema, fact/validation
  rules, error codes), `contractVersion: "1.0"`, ETag/304 + 60s cache;
  contract tests in the demo repo. `factRules`/`validationRules` are
  `string[]` per the contract package schema (structured versions ride along
  as `factRuleDetails`/`validationRuleDetails`).
- [x] Agent manifest shares NodeCatalog + `contractVersion`/`contractUrl`
  (keeping the old `nodes` shape for compatibility).
- [x] Studio reads the contract through `@muonroi/ui-engine-contract`
  `loadContract` (ETag-cached, schema-validated): palette
  label/group/description, config metadata (annotating forms + generating
  controls for BE-only fields/nodes), contract defaults; on fetch failure it
  falls back to the built-in definitions.
- [x] FE core: official `loadContract(url)` shipped in the new
  `@muonroi/ui-engine-contract` package (framework-agnostic, ESM+CJS).
- [ ] Delete hand-written NODE_DEFS in the React/Angular builds;
  two-repo contract tests in CI. (Studio keeps built-in NODE_DEFS as the
  offline fallback + icon/flag source; the contract overrides labels,
  groups, descriptions and config metadata.)

## Phase 1 — Typed client SDK `@muonroi/ui-engine-client` · ~1.5 weeks

- Typed methods: workflow CRUD/version/publish, simulate/run, runs, logs,
  license status, agent, PDF templates/preview, decision tables, FEEL
  evaluate/autocomplete.
- Centralized auth: ApiKey/AgentApiKey/activation token, headers attached
  automatically, the 3 key types clearly distinguished in the API + error
  messages in Vietnamese/English per locale; 401 → coded error + fix
  guidance.
- Resilience: retry while the instance wakes (502/503), timeouts,
  auto-generated/sent correlation ids, request cancellation (AbortSignal)
  for preview/search.
- Generate types from the BE OpenAPI (build-time) to avoid drift; publish to
  npm with a 10-line example.
- Acceptance: the demo Studio replaces all hand-fetching with the SDK; key
  errors show the right guidance.

Status (ecommerce-rule-engine demo, 2026-12-21):

- [x] BE: shared error codes in the contract (`missing-api-key`,
  `missing-agent-api-key`, `validation-failed`, `not-found`) with vi/en
  message + guidance so the SDK/FE shows the right fix per locale.
- [x] SDK `@muonroi/ui-engine-client` built (typed methods, centralized auth,
  wake-retry, correlation ids, timeout/abort) alongside
  `@muonroi/ui-engine-contract`; both versioned for the `^0.2.0` publish via
  GitHub Actions. **npm publish still pending** — the demo's Docker build
  installs `^0.2.0` from npm, so deploys need the publish to land first
  (local development uses the documented `file:` override in
  `frontend/README.md`).
- [x] Demo Studio consumes the SDK: contract via `loadContract`;
  license/activation, workflow list/save/get/duplicate/rename/delete, runs,
  logs, PDF template list/save, generic simulate and run-manual via
  `createMuonroiClient`; remaining un-modelled endpoints (dynamic CRUD,
  campaigns, pricing simulate, AI builder) go through the SDK's generic
  `request()` escape hatch. Blob downloads that need response headers
  (PDF preview page count) still use fetch directly.
- [ ] Generate SDK types from BE OpenAPI at build time; FEEL
  evaluate/autocomplete endpoint on the BE (the SDK method exists; some
  backends do not expose it yet).

## Phase 2 — Basic OSS components · ~3–4 weeks

> **Status 2026-12-21: reduced Phase 2 shipped.** `@muonroi/ui-engine-components`
> 0.3.0 on npm: `<mu-workflow-canvas>` (drag/drop nodes, input/output ports,
> True/False branches, pan/zoom/fit, duplicate/delete; no minimap/multi-select/
> auto-layout yet), `<mu-node-palette>` (contract groups + diacritic-insensitive
> search), `<mu-properties-panel>` (schema-generated form; fact-insert chips
> deferred to the expression/data-picker round) and `<mu-app-shell>` (SaaS
> sidebar/topbar/user menu/tenant switcher). Design tokens (`--mu-*`), SVG
> icons, vi/en i18n, shadow DOM, ESM+CJS+types, headless logic exported.
> Studio demo runs inside the shell with a real dashboard + admin screens;
> `/components-demo.html` proves framework-free embedding against the live
> contract. Still open from this phase: RunHistoryPanel/TraceViewer/
> DecisionTableEditor/LogViewer as components, SentenceSummary, dark theme.

Move the "good enough" parts from rule-components down to OSS (or rewrite
them leaner):

- `WorkflowCanvas`: drag-and-drop nodes, input/output ports, True/False
  branches, pan/zoom/fit, undo, minimap, multi-select, basic auto-layout;
  performance: transform + rAF, redraw only related edges.
- `NodePalette` (groups + search, generated from the contract),
  `PropertiesPanel` (schema-generated form, `{{fact}}` insert chips),
  `SentenceSummary` (workflow described as a sentence).
- `RunHistoryPanel` (per-step timeline), basic `TraceViewer`, basic
  `DecisionTableEditor`, `LogViewer` (level filter/search).
- Design tokens + theme (light/dark), unified SVG icons, vi/en i18n, basic
  accessibility (keyboard, aria, focus), responsive.
- Headless core logic + optional Web Components so any framework can embed
  them; React/Angular adapters stay thin and maintenance-only.
- Commercial keeps: multi-user realtime collaboration, advanced AI builder,
  deep CEP/NRules designers, governance/approval, analytics.
- Acceptance: rebuild the demo Studio using only OSS components + SDK,
  deleting most hand-written JS; component tests (Vitest) + visual regression
  for the canvas.

Interim step done (2026-12-21): the demo repo split cleanly into `backend/`
+ `frontend/`; the former 2,441-line `wwwroot/studio.js` god file is now
ES modules under `frontend/src/` (each < 1,000 lines, enforced by
`npm run check`), built into the backend `wwwroot` with the SDK packages in
`wwwroot/vendor` behind an importmap. This is the structure Phase 2
components will slot into.

## Phase 3 — Seamless BE → FE activation · ~1 week

- BE: `POST /api/ui/activation-token` — with a valid BE license, issue a
  short-lived JWT (15–60 minutes, scope by tier/feature, tenant) for the FE;
  automatic refresh in the client SDK.
- FE: rule-components take the token from the SDK, never asking the user to
  paste a JWT; on expiry they re-request automatically; an expired license →
  soft feature downgrade (read-only) with a clear notice.
- Security: tokens signed with the app's own key (not the license key),
  per-tenant revocation, token-issuance audit via IMLog.
- Acceptance: BE has an Enterprise license → opening Studio unlocks the
  commercial components with zero key-pasting.

Status (ecommerce-rule-engine demo, 2026-12-21):

- [x] BE: `POST /api/ui/activation-token` issues a 30-minute HS256 JWT
  (scope `ui-components` with a valid license above Free; Free/invalid soft-
  downgrades to scope `ui-oss` + `limited: true`),
  `GET /api/ui/activation-status`; dedicated signing key via env
  `UiActivation__SigningKey` (per-process fallback key + Warning if missing),
  issuance audited via IMLog.
- [x] Studio: license badge from activation-status + license status via the
  SDK, token requested once through the SDK (cached until shortly before
  expiry) and kept in memory (`window.__muonroiActivation`) for future
  components.
- [ ] rule-components taking the token from the SDK + auto-refresh on expiry;
  per-tenant revocation; putting the token endpoint behind user
  authentication once real auth exists.

## Phase 4 — One-line host integration + Realtime · ~2 weeks

- BE NuGet `Muonroi.Ui.Engine.AspNetCore` (net8+net9):
  `AddMuonroiUiEngine()` + `MapMuonroiUiEngine()` serving contract, catalog,
  activation token, SignalR hub (run-step streaming, log tail, presence),
  optional static assets.
- FE basic OSS `@muonroi/ui-engine-signalr`: subscribe to runs/logs;
  commercial: simultaneous collaborative editing (light OT/CRDT), comments,
  realtime approval.
- Acceptance: a new BE app attaches Studio in <30 lines of code; running a
  workflow lights up each step in realtime.

## Phase 5 — Ecosystem & quality · ongoing

- Template gallery (one-click installable sample workflows), connector
  catalog (Slack/Gmail/Sheets...) declared via the contract so the FE
  generates forms automatically.
- Docs site: 5-minute quickstart (BE + FE), cookbook, migration guide;
  React/Angular/vanilla examples.
- CI: two-way contract tests, bundle-size budget, a11y checks, Playwright
  e2e on the demo app.
- Versioning: `contractVersion` independent of package versions; changelog +
  deprecation policy.

## Risks & notes

- OSS/commercial boundary: moving components down to OSS is a business
  decision; keep enough commercial value (realtime collaboration, AI,
  governance) to not cannibalize license revenue.
- The rule-components bundle is large today (~15 MB packaged): split into
  per-component lazy loads.
- The contract must stabilize early; breaking changes after Phase 2 get
  expensive — invest in schema review during Phase 0.
- SignalR is fine on free hosting/1 instance; scale-out needs a backplane
  (Redis) — say so clearly in the docs.

## Priority order if resources are limited

Phase 0 → 1 → 3 (highest BE-adaptation value, low effort) → 2 (spread
value) → 4 → 5. After Phases 0+1+3 the current demo drops most glue code —
done as of 2026-12-21, pending the npm publish of the contract/client
packages; after Phase 2 the hand-built canvas itself can be replaced.
