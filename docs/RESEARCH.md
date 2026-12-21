# Nghiên cứu Muonroi Building Block — Rule Engine & PDF Engine

> Phạm vi: clone `muonroi/muonroi-building-block` tại commit `3a620cd`, đối chiếu code thật
> (không chỉ README) + package NuGet `3.0.0` đã publish. Mọi nhận định dưới đây đều có
> bằng chứng từ code/sample hoặc từ quá trình build/chạy thử của project này.

## 1. Bức tranh tổng thể

Muonroi là hệ sinh thái .NET "open-core": lõi OSS (Apache 2.0) gồm rule engine, decision
table, governance, tenancy, observability, PDF engine… và các package thương mại
(`IsCommercialPackage=true`, cần license activation proof) nằm trên lõi OSS.
Xem `OSS-BOUNDARY.md` và `COMMERCIAL-EDITIONS.md` trong repo gốc.

**Cảnh báo quan trọng nhất: README lệch code (README drift).** Nhiều tên API trong README
không tồn tại trong code, ví dụ:

| README nói | Code thật |
|---|---|
| `AddDecisionTableExecution()`, `AddFullFeelEvaluator()`, `AddInMemoryDecisionTableStore()` | `AddDecisionTableEngine(options?)` |
| `AddDecisionTableWebEndpoints()` / `MapDecisionTableEndpoints()` | `AddDecisionTableWeb(...)` + `app.MapControllers()` (thương mại) |
| `AddRuleEngineRuntime(o => o.UsePostgresRuleSetStore(...))` | `AddRuleEngineStore(configuration)` (file-backed) |
| `AddRuleEngineRuntimeWeb()` / hub `/hubs/rule-set-change` | `AddRuleEngineRuntimeWeb(configuration)` / hub `/hubs/ruleset-changes` (thương mại) |
| Hit policy: Unique/Any/First/All/Collect/RuleOrder | Enum thật: `First, Unique, Collect, Priority, OutputOrder, CollectSum/Min/Max/Count` — và executor chỉ implement 4/9 |

Kết luận thực dụng: **luôn đọc code/sample, đừng tin README** khi tích hợp.

## 2. Feature map theo package

### 2.1 Muonroi.RuleEngine.Abstractions (OSS)
- `IRule<TContext>`: `Code`, `Order` (priority), `DependsOn` (mã rule chạy trước),
  `HookPoint`, `Type`, `EvaluateAsync(ctx, FactBag, ct) -> RuleResult`, `ExecuteAsync`.
- `FactBag`: kho fact dùng chung giữa các rule (`Set/Get<T>/TryGet/AsReadOnly`, indexer).
  `Get<T>` trả `default` khi thiếu/sai kiểu — tiện nhưng dễ nuốt lỗi typo tên fact.
- `RuleResult.Passed()/Success()/Failure(params string[])`.
- `ExecutionMode`: `AllOrNothing` (dừng ở lỗi đầu), `BestEffort` (chạy hết, gom lỗi),
  `CompensateOnFailure` (rollback rule `ICompensatableRule` theo thứ tự ngược).
- `OrchestratorResult`: `IsSuccess, Facts, RuleResults (theo Code), Errors, CompensationErrors`.
- `IHookHandler<TContext>` (BeforeRule/AfterRule/Error), `IRuleEventListener<TContext>`
  (matched/fired + fact changes), `[RuleGroup]`, `[TenantRuleGroup]`, `[MExtractAsRule]`.

### 2.2 Muonroi.RuleEngine.Core (OSS) — trái tim
- `RuleOrchestrator<TContext>`: topo-sort theo `DependsOn` + `Order`, phát hiện cycle,
  hook, tracing (Activity/telemetry), quota theo tenant (nếu đăng ký), license guard
  (no-op nếu không đăng ký governance).
- `ExecuteAsync` **ném exception khi rule fail**; `ExecuteWithResultAsync(ctx, mode, ...)`
  trả kết quả có cấu trúc — dùng cái này cho API cần trace/reason.
- DI: `AddRuleEngine<TContext>()` (alias của `AddMRuleEngine<TContext>`),
  `AddRulesFromAssemblies(...)` quét assembly bằng Scrutor, đăng ký scoped
  `IRule<>`/`IHookHandler<>` + keyed orchestrator theo `RuleGroup`.
  Rule có constructor injection bình thường.
- Có `MRuleEngineBuilder`, workflow runner/router, `AuditTrailHook`, `RuleAuditLogger`.

### 2.3 Muonroi.RuleEngine.SourceGenerators (OSS) — mạnh nhưng có bug
- `[MExtractAsRule("CODE", Order=, DependsOn=[...])]` trên method thường →
  generator sinh class `CODERule : IRule<TContext>`, kết quả trả về nằm ở
  `FactBag["CODE:result"]`; `AddGeneratedRules()` cũng được sinh ra.
- **Bug đã kiểm chứng (3.0.0):** class generated khai báo
  `Dependencies => [typeof(IMLog<CODERule>)]` (dependency constructor của chính nó),
  trong khi `RuleOrchestrator.Order()` coi `Dependencies` là dependency *rule theo Type*
  → ném `RuleDependency: IMLog`. Nghĩa là rule generated **không chạy được với
  orchestrator** nếu đăng ký nguyên trạng. Project này bọc bằng adapter
  (`GeneratedRuleAdapter`) delegating vào logic generated, sửa metadata.
- **Yêu cầu SDK:** analyzer build với Roslyn 4.13; SDK .NET 8 (compiler 4.11) bỏ qua
  generator một cách lặng lẽ (chỉ warning CS9057) → rule biến mất, orchestrator fail
  vì thiếu dependency. Cần **.NET 9 SDK trở lên** để build (app vẫn target net8.0).
  Project pin bằng `global.json` + Docker build image `sdk:9.0`.
- Analyzer đi kèm (CodeStandards `MBB*`, rule-gen `MRG005`) khá ồn: `MRG005` báo
  DependsOn không tìm thấy vì generator chỉ nhìn thấy rule extracted, không thấy
  rule viết tay. Project suppress có chọn lọc và ghi rõ lý do trong csproj.

### 2.4 Muonroi.RuleEngine.DecisionTable (OSS) — DMN/FEEL
- Model `DecisionTable` (Id, Name, HitPolicy, Input/OutputColumns, Rows, Version, TenantId),
  cell là biểu thức FEEL dạng string (`>= 1000`, `"vip"`, `-` wildcard).
- `IDecisionTableExecutor.ExecuteAsync(table, inputs) -> {Matched, Outputs, MatchedRowIds, EvaluationTime}`.
- DI thật: `AddDecisionTableEngine(options?)` đăng ký executor, `FullFeelCellEvaluator`
  (FEEL đầy đủ, fallback simplified), validator, overlap/gap/redundancy detector,
  differ, converter JSON/XML/Excel, DMN 1.3 import/export (static `DmnImporter/DmnExporter`),
  `DecisionTableToRuleConverter` (bảng → `IRule<TContext>`).
- Store: không cấu hình DB → `InMemoryDecisionTableStore` (có versioning + audit);
  có Postgres/SqlServer connection string → EF store nội bộ. **Không có đường SQLite**
  (DbContext internal) → app tự persist JSON bảng vào SQLite và đưa executor chạy,
  hoặc tự implement `IDecisionTableStore` (interface public, đầy đủ).
- Bẫy: cell khớp **theo vị trí index**, `ColumnId` bị bỏ qua — thứ tự cell phải khớp
  thứ tự cột; input lookup theo `column.Name` bằng comparer của dictionary truyền vào
  (nên dùng `OrdinalIgnoreCase`); `Unique` ném exception khi >1 row khớp;
  5/9 hit policy (OutputOrder/CollectSum/Min/Max/Count) chưa implement, lặng lẽ lấy row đầu.

### 2.5 Muonroi.Rules / FEEL — deprecated
- Package `Muonroi.Rules` đã deprecated, type gắn `[Obsolete]`; FEEL evaluator thật nằm
  trong `Muonroi.RuleEngine.DecisionTable.Feel` (`FeelEvaluator.Evaluate/EvaluateValue` static).
  Sample `Quickstart.DecisionTable` vẫn gọi `AddFeelWeb()` của package cũ — đừng bắt chước.

### 2.6 Muonroi.RuleEngine.Runtime (OSS) — dynamic rules
- `AddRuleEngineStore(configuration)`: ruleset JSON **file-backed** (zero DB),
  version `v{n}.json` + `active.txt` theo tenant/workflow, cache bộ nhớ,
  hot-reload trong process (save/activate → invalidate cache → lần chạy sau dùng bản mới).
- `RulesEngineService`: `SaveRuleSetAsync/SetActiveVersionAsync/ValidateRuleSetAsync/
  ExecuteWithResultAsync<TContext>(workflow, ctx)/DryRunAsync`.
  Định dạng ruleset: Microsoft RulesEngine `Workflow[]`, code-workflow, hoặc flow-graph JSON.
- Adapter biến FEEL/decision-table/JS(Jint)/Liquid/connector/sub-flow thành `IRule<TContext>`.
- Bẫy: workflow không tồn tại → trả success rỗng lặng lẽ; tắt runtime cache đăng ký
  factory trả `null!`; mọi method qua license guard (no-op nếu không đăng ký governance).
- Bản Postgres nằm ở `Muonroi.RuleEngine.EntityFrameworkCore`
  (`AddMRuleEngineWithPostgres`, approval workflow, canary rollout, RLS theo tenant) —
  Postgres-only + premium feature check, không có SQLite.

### 2.7 Các package .Web — thương mại
- `Muonroi.RuleEngine.DecisionTable.Web` và `Muonroi.RuleEngine.Runtime.Web`:
  `IsCommercialPackage=true`, gọi `RequireMinimumTierFromProof(LicenseTier.Licensed, ...)`
  → **ném exception khi start nếu không có license proof**. Có sẵn controller CRUD/execute/
  versions/audit, Razor editor, SignalR hub hot-reload cross-node.
  Phase 1 không phụ thuộc; tự viết controller mỏng trên service OSS.

### 2.8 Muonroi.AspNetCore.RuleEngine, CEP, NRules, Proliferation, Caching.Redis
- `AspNetCore.RuleEngine`: controller/extension/telemetry tích hợp ASP.NET Core cho engine.
- `RuleEngine.CEP`: complex event processing (window, pattern) — cần hạ tầng event stream;
  phase 1 mô phỏng tín hiệu velocity trong rule thường, CEP để phase 2/3.
- `RuleEngine.NRules`: adapter NRules (forward-chaining) cho bài toán suy luận nhiều vòng.
- `RuleEngine.Proliferation` (+Persistence): sinh/mở rộng rule bằng "brain"/scenario —
  hướng nâng cao, cần đánh giá riêng về độ chín và chi phí vận hành.
- `Caching.Redis/RuleEngine`: notifier thay đổi ruleset qua Redis cho hot-reload cross-node
  (phải tự wiring, không tự chọn). Single-node không cần.
- Tenancy/Governance/Observability: tenant context, quota, license guard, OpenTelemetry —
  chạm vào engine qua `TenantId` trong context, quota tracker, tracer. Đăng ký governance
  sẽ kích hoạt license guard trên các đường premium — cân nhắc kỹ trước khi bật.

### 2.9 Muonroi.RuleEngine.Testing (OSS)
- `MRuleTestBuilder<TContext>` (ForRule/ForOrchestrator), `MRuleOrchestratorSpy`,
  `MFactBagAssertions` (`facts.MShould().Contain(key, value)`).
- Giới hạn: builder yêu cầu `TContext : class, new()` — context dùng `required`
  members như của project này không dùng được trực tiếp; phase 1 dùng
  `MFactBagAssertions` + integration test qua `WebApplicationFactory`.

## 3. PDF Engine

### 3.1 Package
- `Muonroi.Pdf` (engine), `Muonroi.Pdf.Abstractions` (API/options), `Muonroi.Pdf.Governance`
  (policy), `Muonroi.Pdf.DesignSystem.Default` (template hệ thống — **không thấy trên NuGet**
  tại thời điểm kiểm tra), `Muonroi.Pdf.SourceGenerators` (`[PdfTemplate]` typed renderer),
  `Muonroi.Templating.Scriban` (template Scriban + FactBag), `Muonroi.Pdf.Enterprise`
  (thương mại — không phụ thuộc ở phase 1).

### 3.2 API thật (từ sample `Muonroi.Pdf.Samples`)
```csharp
builder.Services.AddPdf(builder.Configuration);          // Muonroi.Pdf.Extensions
IMPdfService pdf;                                        // Muonroi.Pdf.Abstractions
PdfRenderResult r = await pdf.RenderAsync(html, stream, new PdfRenderOptions {
    PageSize = PdfPageSize.A4, Margins = PdfMargins.Uniform(15),
    Header = new PdfHeaderFooter(CenterHtml: "...", RightHtml: "Trang counter(page)/counter(pages)"),
    Footer = new PdfHeaderFooter(CenterHtml: "..."),
    TemplateId = "invoice"
});
// r.PageCount, r.ByteCount, ...
```
- Pure-managed HTML→PDF: không browser, không native binary; font Liberation đóng gói sẵn.
- Policy governance fail-loud: CSS ngoài subset hỗ trợ (vd `position:fixed`,
  `display:flex` khi chưa bật) → `PdfPolicyException` với danh sách vi phạm.
- `PdfConfigs:Policy:AllowModernLayout=true` bật Flexbox thật (Grid vẫn bị chặn ở
  policy legacy theo comment trong code, dù sample có scenario grid).
- **Bẫy content-root:** config đọc từ `appsettings.json` theo content root; chạy DLL
  từ thư mục khác sẽ mất config → flex bị chặn. Chạy bằng `dotnet run --project ...`
  hoặc set env `PdfConfigs__Policy__AllowModernLayout=true`.
- Template hoá đơn/báo giá/báo cáo trong project này viết tay theo subset được hỗ trợ
  (table, float, flex header, header/footer + page counter), escape toàn bộ dữ liệu
  người dùng, branding theo tenant (tên shop + màu). Lý do không dùng
  DesignSystem.Default: package không có trên NuGet; khi publish sẽ đánh giá lại.

## 4. Sample đáng học / đáng tránh
- Học: `Quickstart.RuleEngine` (wiring tối thiểu), `RuleSourceGen` (ý tưởng source-gen,
  nhưng runtime vướng bug ở mục 2.3), `Muonroi.Pdf.Samples` (8 scenario PDF chạy được),
  `LoanApproval`/`FraudDetection` (domain rule), `MultiTenantSaaS` (tenancy).
- Tránh bắt chước nguyên trạng: `Quickstart.DecisionTable` (Postgres + package Web
  thương mại + `AddFeelWeb()` deprecated), các sample stub đăng ký rỗng.

## 5. Phiên bản & tương thích đã kiểm chứng
- NuGet: `Muonroi.RuleEngine.Core/Abstractions/DecisionTable/Testing/SourceGenerators`,
  `Muonroi.Pdf`, `Muonroi.Pdf.Governance`, `Muonroi.RuleEngine.Runtime` đều có bản `3.0.0`
  thẳng hàng. Project dùng PackageReference 3.0.0 (độc lập, không cần clone).
- Transitive kéo EF Core Sqlite `>= 8.0.24` → project phải pin EF Core 8.0.24
  (pin thấp hơn gây NU1605 downgrade error).
- Build SDK: .NET 9.0.321 (bắt buộc vì source generator), target `net8.0`,
  runtime ASP.NET Core 8.0.34.

## 6. Bổ sung từ nghiên cứu sâu (đối chiếu code từng package)

### Licensing — điểm cần quyết định trước khi lên production
- "OSS" không đồng nghĩa "không gate": một số package Apache vẫn gọi
  `EnsureFeatureOrThrow(FreeTierFeatures.Premium.*)` (rule-engine, multi-tenant,
  distributed-cache, audit-trail…) và ném lỗi nếu không có `LicenseState`.
  `COMMERCIAL-EDITIONS.md` xếp `rule-engine` vào tier trả phí.
- Project này **không đăng ký governance/license guard** nên các đường nullable-guard
  (orchestrator, Runtime service) chạy như OSS thuần cho demo/học tập.
  Trước khi dùng thương mại cần xác nhận điều khoản với Muonroi — đây là câu hỏi
  pháp lý/licensing, không phải kỹ thuật. Không tự chế `LicenseState` giả cho production.
- `OSS-BOUNDARY.md` chưa liệt kê hết package (AspNetCore.RuleEngine,
  RuleEngine.EntityFrameworkCore, Runtime, Proliferation…) — mặc định Apache theo
  build props nhưng nên xác nhận lại trước khi phụ thuộc dài hạn.

### Core — bẫy bổ sung
- `IMRuleOrchestrator<T>` là contract "chết": Core không implement, DI không đăng ký.
  Inject concrete `RuleOrchestrator<T>` như sample.
- Router Hybrid là tung đồng xu A/B ngẫu nhiên, Shadow trả FactBag rỗng — đừng dùng
  cho pricing thật nếu chưa đọc kỹ. Workflow runner đi đường `ExecuteAsync` ném exception.
- Hook/listener exception bị nuốt (chỉ log); BeforeRule nhận dummy Passed result.
- `[RuleGroup]` keyed orchestrator nhiều khả năng không cô lập rule như quảng cáo
  (keyed orchestrator vẫn inject `IEnumerable<IRule<T>>` unkeyed) — project này dùng
  tenant settings trong context thay vì tenant rule group.
- Authoring manifest (`IRuleAuthoringManifestProvider`, `[MRuleCatalogEntry]`,
  fact schema) là cầu nối cho UI rule-builder — dùng ở phase UI nâng cao.

### Package phụ trợ — kết luận include/defer/exclude
| Package | Kết luận | Lý do ngắn |
|---|---|---|
| AspNetCore.RuleEngine | Defer | Auto-CRUD + UI ordering in-memory, không phải evaluate API |
| RuleEngine.EntityFrameworkCore | Phase 2 (Postgres) | Control-plane persistence/approval/canary/RLS; Postgres-only + license gate; không có execution-history entity |
| RuleEngine.CEP | Phase 2 | Window in-memory sạch, không gate, nhưng single-node, không tự trigger rule |
| RuleEngine.NRules | **Exclude** | Vendor đóng băng `[FROZEN]`, DI `[Obsolete]` |
| Proliferation (+Persistence) | Phase 2/3 | AI sinh scenario test cho rule (Ollama/OpenAI/Claude), 308 test; cần LLM infra + xác nhận license |
| Caching.Redis (RuleEngine) | Defer | Thương mại + gate distributed-cache; single-node dùng in-memory notifier |
| Observability | Defer | OSS nhưng gate audit-trail khi start; phase 1 dùng trace hook + log thường, phase 2 wire OpenTelemetry thủ công với source/meter `Muonroi.RuleEngine` |

### PDF — đính chính quan trọng
- Chỉ có một DI entry point `AddPdf(IConfiguration)`; không có `AddMPdfService`/
  `AddPdfGovernance`/`AddPdfDesignSystem` như README. DesignSystem/Governance không có DI extension.
- Override per-call trong `PdfRenderOptions` (`Policy`, `FontResolver`,
  `ResourceResolver`, `UserStyleSheet`, `DefaultEncoding`, `CorrelationId`)
  **bị implementation bỏ qua lặng lẽ** — muốn đổi policy phải pre-register
  `IPdfCssPolicy` trước `AddPdf` (TryAdd contract).
- `PdfRenderResult.TemplateHash` luôn rỗng; `RenderMultiPageAsync` bỏ qua header/footer.
- `Muonroi.Pdf.DesignSystem.Default` và `Muonroi.Pdf.SourceGenerators` có
  `IsPackable=false` trong repo (không publish từ trạng thái này; kiểm tra NuGet
  cũng không thấy DesignSystem) — muốn dùng phải ProjectReference. Template
  invoice/receipt/report hydrate bằng replace `{{Token}}` thủ công + tự build
  HTML dòng hàng; **đừng hydrate bằng Scriban** (key bị lowercase → render rỗng).
- `[PdfTemplate]` source generator: token `{{Property}}` phẳng, không escape HTML,
  thiếu file template → HTML rỗng lặng lẽ; sample đi kèm render literal `{Model.Id}`.
  Phase 1 không dùng; template viết tay + escape rõ ràng an toàn hơn.
- Scriban (`AddScribanTemplating`): biến phải viết lowercase, không auto-escape,
  parse lại mỗi lần gọi. Là đường phase 2 cho shop tự sửa mẫu hoá đơn.
- Giới hạn hiệu dụng: HTML tối đa 2 MiB theo policy (dù config cho 8 MiB),
  ảnh chỉ `data:` URI PNG/JPEG, không fetch network/file, font Liberation đóng gói
  (có test dấu tiếng Việt trong repo), không có khổ giấy tuỳ biến/thermal.

## 7. Muonroi UI Engine (muonroi/muonroi-ui-engine) — nghiên cứu 2026-12-21

Registry kiểm chứng: npm có `@muonroi/ui-engine-core@0.1.22`,
`-react@0.1.25`, `-angular@0.1.22`, `-primeng@0.1.22`,
`-rule-components@0.1.29` (thương mại, ~15.2 MB unpacked, kéo Monaco/CodeMirror/
xyflow/React/SignalR); NuGet `Muonroi.Ui.Engine.Mvc` chỉ có `0.1.0`.
Source public (0.1.22) chậm hơn npm ở react/rule-components — không audit hết
được bản sẽ ship.

Bản chất OSS core: **manifest contract + headless runtime**, không phải thư viện
component: schema `mui.engine.v1|v2` (screens/slots/componentType/actions/
dataSources/ruleBindings/componentRegistry/authProfile), render *plan* chứ không
render DOM, không custom element/form/table/CSS. React adapter chỉ bọc các
element thương mại (`MuDecisionTableReact`, `MuRuleFlowDesignerReact`…) + nav
model; không có OSS React renderer. Angular adapter còn hard-depend package
thương mại. MVC bridge rất mỏng: không DI/route/sample, POCO manifest v1 +
tag helper, target net9.0 — tự viết ~100 dòng còn ít rủi ro hơn.

Toàn bộ widget thật (23 Lit element: decision-table, flow designer, trace
viewer, result panel, FEEL playground, CEP…) nằm ở
`@muonroi/ui-engine-rule-components` thương mại, gate bằng activationProof
(feature key như `rule-components.decision-table`); không có license thì render
màn hình "License required". Không phụ thuộc/fake activation trong project này.

**Quyết định phase 1**: UI manifest-driven tự viết (wwwroot, không Node runtime,
nhẹ cho Render Free) + adapter layer, đồng thời server phát đúng contract OSS:
`GET /api/v1/auth/ui-engine/current` (manifest v2), `/contract-info`,
`/ui-engine/catalog/{rules,bindings,graph}`. Component thương mại khai báo trong
`componentRegistry` với `requiredTier: "Licensed"` và customElementTag tương ứng
(`mu-decision-table`, `mu-rule-trace-viewer`…) để khi có license chỉ cần
lazy-load bundle qua `bundleUrl` + thay widget registration, không sửa layout.
Graph JSON (nodes/edges/metadata) và `apiBaseUrl` đã tương thích hướng flow designer.
