# Static rule analysis before publish (branch A)

The Studio checks rules **before** they go live, using the core
`IRuleStaticAnalyzer` (`Muonroi.RuleEngine.DecisionTable.Analysis`):
overlapping/conflicting rules, rules that can never run, numeric
threshold gaps and exact duplicates — explained in plain Vietnamese
with a concrete fix, never raw codes/JSON in the message.

## Publish policy (the one rule)

- **Warnings and infos never block.** The owner sees them in a confirm
  dialog ("Vẫn xuất bản" / "Ở lại sửa tiếp") and may publish anyway.
- **Only a severe conflict blocks publishing**: same conditions with
  different results, or an overlap the table's hit policy forbids
  (UNIQUE / ANY). The result would otherwise depend on row order or
  fail at run time.
- **Drafts are never blocked**; findings ride along in the save
  response (`staticAnalysis`) so the UI can show them while editing.
- The server re-checks on both save paths
  (`POST /api/studio/workflows`, `POST /api/studio/promotion-wizard/save`)
  and returns `400 { code: "static-analysis-conflict", staticAnalysis }`
  for a blocked publish — the dialog is guidance, not the gate.

## Endpoints (read-only, tenant-scoped)

| Endpoint | Body | Analyzes |
|---|---|---|
| `POST /api/studio/rule-analysis/workflow` | `{ tenantId, graph }` | Every `decisionTable` step's table (with the step's hit-policy override) + stacked `customDiscount` steps as a COLLECT ruleset |
| `POST /api/studio/rule-analysis/decision-table` | `{ tenantId, tableId }` or `{ tenantId, table, numericDomains? }` | One saved or inline table; `numericDomains: { subtotal: { min, max } }` also reports gaps below/above the covered range |
| `POST /api/studio/rule-analysis/promotion-wizard` | wizard input | The candidate no-code promotion against the shop's active auto promotions (they stack); only findings involving the candidate are returned |

Response: `{ hasBlockingConflicts, canPublish, summaryVi, findings[] }`
where each finding carries `code`, `severity`
(`error|warning|info`), `severityLabelVi`, `blocking`, `titleVi`,
`messageVi`, `suggestionVi`, `locationVi`, `nodeId`, `rowPositions`.

## Where it shows up

- **Studio canvas**: pressing *Xuất bản* runs the workflow analysis
  first (`frontend/src/rule-analysis.js`).
- **Promotion wizard**: pressing *Xuất bản khuyến mãi* runs the
  promotion analysis (duplicate / stacking vs active auto promotions).

## Limits (conservative by design)

- Cell expressions outside the supported syntax (arbitrary FEEL) are
  opaque: compared by normalized text only, so the analyzer may miss a
  problem there but never invents one.
- Multi-column gaps are reported only when coverage is provable (rows
  restricted on other columns cannot fill a gap for every input).
- Condition/segment branch nodes are not pairwise-analyzed (branching
  semantics make overlap normal there); decision tables, stacked
  discounts and auto promotions are the analyzable rulesets.
