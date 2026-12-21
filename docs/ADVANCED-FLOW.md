# Advanced flow: loop, merge, sub-workflow

Generic Studio workflows support three advanced-flow nodes (contract group
"Advanced flow" / "Luồng nâng cao"). They execute for real in dry-run and
real runs, appear in per-step run history, and are declared once in
`NodeCatalog`, so the Studio palette/forms, the UI contract
(`GET /api/ui/contract`) and the Agent API manifest all expose them with
friendly vi/en labels.

## Loop (`loop`)

Ports: **Each item** (`each`) and **After loop** (`done`) — the first
non-True/False multi-port node, rendered generically from contract ports by
`@muonroi/ui-engine-components` 0.6.0+.

- `sourceFact`: list fact to iterate. Accepted shapes: JSON array string
  (sample data `items=[100,200,300]`, webhook payload, HTTP JSON body),
  a real list, or a comma-separated string.
- Body: steps connected from the Each item port. The body ends at an edge
  back into the loop node, an End node, or when the path runs out of edges.
  Inside the body, `itemFact` (default `item`) holds the current item —
  object items also flatten to `item_<field>` — and `indexFact`
  (default `index`) the 1-based iteration number. Data-picker chips expose
  both inside the body.
- Body facts merge back after every iteration (accumulator pattern, e.g.
  `total = total + item`), except the item/index facts.
- `collectFact` values gather into `resultFact` (default `loopResults`) as
  a JSON list; `loopCount` holds completed iterations.
- Safety: `maxIterations` (default 50) with a hard cap of 100; longer lists
  truncate with an explicit trace note. `onItemError`: stop the loop or
  skip the failed item and continue.
- Trace: body steps are labelled `Vòng i/n · …` per iteration in run
  history; the loop step itself summarises count/collect/truncation.

## Fork + merge (`merge`)

- A step with several outgoing plain paths forks parallel branches **only
  when at least two branches converge at a merge node**. Legacy DAG graphs
  (the pricing template, several `dependsOn` edges and no merge) keep the
  previous single-path traversal.
- Branches run sequentially in edge order on cloned records
  (deterministic), then facts a branch changed merge back at the join.
  `mergePolicy`: `lastWins` (default) or `firstWins` for keys several
  branches set. `onBranchError`: `continue` (default, merge the surviving
  branches, run marked partial) or `fail`.
- True/False condition branches may also join at a merge node; the taken
  branch runs and the merge step traces the join.
- A loop's After loop port may fork the same way (several `done` edges
  converging at a merge).

## Sub-workflow (`subWorkflow`)

- Calls another **published** workflow of the same tenant (dropdown via
  `optionsSource: publishedWorkflows` on `GET /api/ui/options`, signed-in
  users only, latest version per name). The seeded demo child
  "Tính phí đóng gói" (packing fee = 2% of subtotal) makes the advanced
  template run out of the box.
- `inputMapping` lines are `childFact=parentFact`; empty copies all parent
  facts. `outputMapping` lines are `parentFact=childFact`; empty merges all
  child facts back. `subWorkflowName`/`subWorkflowVersion` facts record
  what ran.
- Guards: call-stack cycle detection (A → B → A blocked with a friendly
  message) and a nesting depth cap of 3. `onChildError`: stop or continue.
  Dry-run propagates into the child.
- Trace: child steps appear inline in run history prefixed
  `↳ <child name> · …`.

## Building-block fit (integration notes)

- muonroi-building-block already has `SubFlowRuleAdapter` +
  `SubFlowCallStack` in `Muonroi.RuleEngine.Runtime`: same input/output
  fact-mapping contract and cycle-guard semantics. It executes child flows
  from the Runtime rule store (`RulesEngineService.ExecuteSubFlowAsync`),
  while Studio workflows live in this app's `WorkflowDefinitions` table, so
  the adapter cannot be dropped in directly — this implementation mirrors
  its semantics against published Studio workflows instead.
  Friction/proposal: a store-agnostic sub-flow executor abstraction in
  building-block (child graph supplied by callback) would let hosts reuse
  the adapter with their own persistence.
- No loop/merge primitive exists in the Runtime graph adapters today
  (graph execution is rule-orchestrator based); loop/fork-join here is
  Studio-engine level. Proposal: if Runtime graphs grow control-flow
  nodes, align port kinds (`each`/`done`, merge join) with this contract.
- Background jobs were not needed: loop/fork/sub-workflow run inline within
  the existing run; long loops are bounded by the iteration cap.

## Template

Studio template **"Luồng nâng cao: lặp + gộp nhánh + quy trình con"**:
loop over `items` collecting line totals, fork two checks that merge, then
call the packing-fee sub-workflow and notify. Sample facts ship with
`items=[100,200,300]`, `total=600`.
