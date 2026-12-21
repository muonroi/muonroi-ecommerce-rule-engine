# Muonroi Studio frontend

Vanilla ES modules, no bundler, no CDN. The build copies `src/` plus the
published `@muonroi/ui-engine-contract` / `@muonroi/ui-engine-client` /
`@muonroi/ui-engine-components` dist
files into the backend `wwwroot` (SDK files land in `wwwroot/vendor/`, bare
imports resolve through the importmap in `src/studio.html`).

## Layout

| File | Responsibility |
|---|---|
| `src/main.js` | Entry point: navigation, demos, init wiring |
| `src/state.js` | Shared mutable state object `S` (former top-level `let`s) |
| `src/util.js` | DOM/format helpers, toast |
| `src/api.js` | `@muonroi/ui-engine-client` factory, generic `api()` escape hatch, ApiKey field, license/activation badge |
| `src/workflow-utils.js` | Node definitions, merged UI contract (`loadContract` from `@muonroi/ui-engine-contract` + built-in fallback), sentences, client validation, shared form/fact helpers |
| `src/workflow-editor.js` | Host adapter for the OSS Web Components (`<mu-node-palette>`, `<mu-workflow-canvas>`, `<mu-properties-panel>` from `@muonroi/ui-engine-components`): graph/undo sync, dynamic panel wiring, sentence/validation chrome, step wizard list |
| `src/simulation.js` | Try-it panels (pricing, generic, automation, campaign) |
| `src/workflows.js` | Templates, save/publish, My Workflows |
| `src/runs-logs.js` | Run history, system log viewer, outbox |
| `src/data.js` | Data tab: dynamic CRUD records + rule trace |
| `src/pdf-designer.js` | PDF report designer (bands, fields, properties, preview) |
| `src/wizard-ai.js` | Create-workflow wizard, AI builder, agent panel |
| `src/icons.js` | Inline SVG line icons (no emoji), `data-icon` hydration |
| `src/index.html`, `src/studio.html`, `src/studio.css` | Pages + styles |

Every module stays under 1000 lines (`npm run check` enforces it and runs
`node --check` on all sources). User-facing strings are Vietnamese; code and
comments are English.

## Build

```bash
cd frontend
npm install        # @muonroi/ui-engine-{contract ^0.3.0, client ^0.4.0, components ^0.5.0}
npm run check
npm run build      # -> ../backend/src/MuonroiRuleEngine.Api/wwwroot
```

Then run the backend; it serves the built `wwwroot` as static files.
`wwwroot` is generated output and is gitignored — never edit it by hand.

## Pre-publish local override (until the SDK packages are on npm)

The SDK dependencies only resolve once
`@muonroi/ui-engine-contract` and `@muonroi/ui-engine-client` are published.
To develop against a sibling `muonroi-ui-engine` checkout before that, point
npm at the local packages with `file:` paths **locally only — do not commit
this change**:

```bash
cd frontend
# 1. Temporarily edit package.json: replace both dependency versions with
#    "file:../../muonroi-ui-engine/packages/m-ui-engine-contract" and
#    "file:../../muonroi-ui-engine/packages/m-ui-engine-client", and add
#    "overrides": {"@muonroi/ui-engine-contract":
#      "file:../../muonroi-ui-engine/packages/m-ui-engine-contract"}
#    (the override is needed because the client package depends on the
#    contract via the workspace protocol inside its own repo).
# 2. Build the sibling packages first (their dist/ must exist), then:
npm install --ignore-scripts
npm run build
# 3. Revert package.json and delete package-lock.json before committing.
```

The Docker build uses the published SDK dependencies and needs no
override once the packages are on npm.
