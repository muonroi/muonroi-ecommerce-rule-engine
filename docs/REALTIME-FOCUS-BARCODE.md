# Focus mode, realtime presence/run progress, PDF barcode/QR

Batch: editor focus mode, SignalR realtime (presence, run progress,
workflow-saved, optimistic-concurrency version check), and real Code 128 /
QR blocks in the PDF designer.

## 1. Focus mode

- Generic in `@muonroi/ui-engine-components` 0.7.0: `mu-app-shell` gains a
  `focus` attribute / `focusMode` property / `toggleFocus()`. Sidebar and
  topbar hide, content fills the viewport, nothing re-renders (graph,
  selection and zoom live in the canvas element and are untouched). `Esc`
  exits automatically; both paths emit `focus-change {focus}`.
- Studio wiring: "Toàn màn hình / Tập trung" buttons in the workflow and
  PDF toolbars. Entering also requests browser fullscreen (best-effort;
  the focus layout works when fullscreen is denied) and fit-to-view on the
  workflow canvas. `body.focus-mode` CSS hides Studio chrome (header, hero,
  tabs, guide, template row, sentence, My Workflows) so only
  palette + canvas + properties + run panel (or the PDF designer grid)
  remain. Exiting via the button, `Esc`, or leaving browser fullscreen
  (`fullscreenchange` sync) restores everything.

## 2. Realtime (SignalR)

Backend hub `GET /hubs/studio` (`Hubs/StudioHub.cs`), registered through the
building-block package **Muonroi.SignalR 3.0.0**
(`AddSignalRWithTenant` + its `TenantHubFilter`).

- Auth: existing user session (cookie, Bearer, or `access_token` query as
  sent by the official SignalR browser client). Anonymous connections are
  aborted. The tenant group (`tenant:{tenantId}`) is derived from the
  session, never from client input — guest demo sessions each own a tenant,
  so guests never see each other; host admin sits in its own `host` group.
- Presence: in-memory registry per process (single demo instance), one
  entry per connection. Client calls `SetPresence(workflowName, mode)`
  (`viewing|editing`), `GetPresence()` returns a snapshot; server pushes
  `presenceChanged {tenantId, users[]}` on join/leave/update.
- Run progress: `WorkflowRunService` pushes `runStarted`, one
  `runProgress` per executed step (engine `Context.OnStep` callback, chained
  so order is preserved, sub-workflow steps included), and `runCompleted`
  (also for campaign/CRUD recorded runs). Studio highlights the running
  node on the canvas and lists steps live; completion raises a toast.
- Workflow saved: `WorkflowSaveService` pushes
  `workflowSaved {workflowId, name, version, status, savedBy, savedByName}`.
  Studio warns with a reload banner when someone else saved a newer version
  of the workflow currently open.
- Version check (anti-overwrite): `POST /api/studio/workflows` and the Agent
  API accept `expectedVersion`. On mismatch: `409
  {code:"version-conflict", currentVersion, expectedVersion}` with a
  Vietnamese explanation. Studio sends the version it loaded
  (`S.loadedWorkflowVersion`) and surfaces the conflict instead of
  overwriting. Omitting `expectedVersion` keeps the old behavior.
- Client SDK 0.5.0: `WorkflowPayload.expectedVersion` plus typed realtime
  event payloads (`PresenceChangedEvent`, `WorkflowSavedEvent`,
  `RunStartedEvent`, `RunProgressEvent`, `RunCompletedEvent`).
- Components 0.7.0: new `<mu-presence>` bar (dedupes connections per user,
  highlights co-editors of `current-workflow`, warns when >1 editor).
- Studio uses the official `@microsoft/signalr` browser client, vendored
  into `wwwroot/vendor/signalr` by the frontend build (no CDN), with
  automatic reconnect; presence is re-announced after reconnect.

### Building-block friction (Muonroi.SignalR)

1. `AddSignalRWithTenant` registers `TenantHubFilter` whenever
   `MultiTenantConfigs:Enabled` is true — and that option **defaults to
   true**, so the filter is effectively always on. The filter requires
   `ITenantIdResolver`, `MTokenInfo`, and `ILicenseGuard` in DI; none are
   registered by the package itself, and the README quick-start does not
   mention them. We register adapters (`Services/StudioRealtime.cs`):
   a session-based `ITenantIdResolver` (the filter then publishes
   `TenantContext.CurrentTenantId` per invocation, as designed), an
   `MTokenInfo` instance, and a Free-mode `ILicenseGuard` fallback
   (the real guard is only registered with a Licensed+ tier, so Free/OSS
   hosts would otherwise fail DI on the first hub invocation). The fallback
   must be permissive: packages treat a *missing* guard as Free mode and
   skip gates, so a throwing fallback breaks pricing/PDF
   (`RuleOrchestrator.EnsureFeature("rule-engine")`, caught in smoke test).
2. With `MTokenInfo.MultiTenantEnabled = true` the filter calls
   `guard.EnsureFeature(FreeTierFeatures.Premium.MultiTenant)` — presence
   would become a premium-gated feature and throw in Free mode. We keep it
   `false` (tenant isolation is enforced by session-derived hub groups);
   flipping it on is a product decision, not a code change.
3. The package is a commercial package (`IsCommercialPackage`) while its
   README badge says Apache-2.0 — worth aligning upstream.
4. No presence/run-progress primitives upstream: `MUiEngineHub` only
   broadcasts schema changes. Presence registry, groups and event shapes
   are app-level here; a generic presence service in Muonroi.SignalR would
   be reusable.
5. `@muonroi/ui-engine-signalr` (schema watcher) is not used: it targets
   the schema hub, not Studio presence. The Studio uses the official
   SignalR client directly.

## 3. PDF barcode / QR

- `Pdf/BarcodeSvg.cs`: dependency-free encoders rendered as inline SVG into
  the sanitized HTML fed to Muonroi.Pdf.
  - **Code 128 subset B** (printable ASCII), mod-103 checksum, quiet
    zones, human-readable caption (HTML-escaped).
  - **QR Code byte mode, EC level M, versions 1–10** (UTF-8 payloads up to
    213 bytes): Reed–Solomon over GF(256), block interleaving, standard
    mask-penalty selection. Verified byte-for-byte against the `qrcode`
    npm reference encoder (matrix + mask) for versions 1/2/3/6 payloads.
- New PDF block types `barcode` and `qrCode`; the old `qrPlaceholder` now
  renders a real, scannable QR of its substituted text (existing templates
  upgrade in place). Payloads bind facts/fields via `{{variables}}`
  (`{{customer.id}}`, `{{order.total}}`, workflow facts in `generatePdf`).
  Invalid payloads (non-ASCII barcode text, over-long QR) degrade to a
  Vietnamese note inside the PDF instead of failing the render.
- Default invoice template gains a `barcode` block (`{{customer.id}}`)
  under the QR. Designer toolbox: "Mã QR thanh toán", "Mã QR",
  "Mã vạch Code 128" with Vietnamese property hints; preview is the real
  PDF, so what you scan is what ships.
- Friction: Muonroi.Pdf has no barcode/QR encoder or SVG barcode helper,
  so the encoders live in the app. They are generic (no app types) and
  could move upstream into Muonroi.Pdf as `BarcodeSvg`-style helpers.
  Inline SVG rects render correctly through the Muonroi.Pdf HTML pipeline
  (verified in preview/download).

## Tests

- Backend `RealtimeBarcodeTests`: Code 128 values/modules vs bwip-js
  reference, caption escaping, QR matrix vs reference encoder, version
  selection, PDF HTML contains bound SVG + graceful degradation,
  save `expectedVersion` 409 → fresh save OK, SignalR two connections in
  one tenant (presence, SetPresence, workflowSaved, runProgress,
  runCompleted), anonymous connection rejected.
- Components `focus-presence.spec.ts`: focus toggle/events, Esc exit keeps
  content, presence dedupe/highlight/co-editing warning, offline state.
