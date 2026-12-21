# Kế hoạch dựng project áp dụng Muonroi Rule Engine + PDF Engine

Domain showcase: **nền tảng quyết định giá/đơn hàng e-commerce** (pricing/order decision
platform) — một domain duy nhất nhưng chạm được hầu hết sức mạnh của thư viện một cách
nhất quán: rule biên dịch, decision table/FEEL, promotion động, risk/velocity,
multi-tenant theo shop, audit trace, và PDF hoá đơn/báo giá/báo cáo quyết định.

## Kiến trúc phase 1 (đã build)

```
Client ──► ASP.NET Core API (minimal hosting + controllers, Swagger)
             │
             ├─ PricingService ──► RuleOrchestrator<OrderContext> (Muonroi.RuleEngine.Core)
             │     ├─ Rule viết tay: CART_VALIDATION → STOCK_ELIGIBILITY → CUSTOMER_TIER
             │     ├─ Rule source-generated [MExtractAsRule]: LOYALTY/SEASONAL/FIRST_ORDER
             │     │    (qua GeneratedRuleAdapter sửa bug metadata — xem RESEARCH.md 2.3)
             │     ├─ DECISION_TABLE_PRICING ──► IDecisionTableExecutor (FEEL)
             │     │    bảng discount/shipping/tax persist JSON trong SQLite, versioned
             │     ├─ COUPON_PROMOTION ──► promotion động trong DB (versioned, sửa không redeploy)
             │     ├─ RISK_ASSESSMENT ──► tín hiệu velocity + lịch sử execution trong DB
             │     └─ FINAL_PRICING ──► approve / review / reject + reasons
             │     AuditTraceHook (IHookHandler) ghi trace từng rule (kết quả, lỗi, thời gian)
             ├─ EF Core + SQLite: Shops (tenant), Promotions (version), DecisionTables
             │    (JSON + version), Executions (input/output/trace audit)
             └─ PdfDocumentService ──► IMPdfService (Muonroi.Pdf): invoice / quotation /
                  decision-report PDF, branding theo tenant, header/footer + page counter
```

Nguyên tắc: rule chỉ đọc `OrderContext` + `FactBag`, không đọc HTTP; mọi quyết định
đều giải thích được bằng `reasons[]` + `trace[]`; `ExecutionMode.BestEffort` để API
trả đủ lý do thay vì ném exception ở rule đầu tiên fail.

## Phase 1 — MVP+ (đã làm trong project này)

| Hạng mục | Trạng thái |
|---|---|
| Rule C# biên dịch, DependsOn graph, Order/priority, FactBag, execution mode | ✅ |
| Source-generator `[MExtractAsRule]` (kèm adapter sửa bug + pin SDK 9) | ✅ |
| Hook/audit trace từng rule + persist execution history | ✅ |
| Decision table FEEL (discount/shipping/tax), First hit policy, validator khi upsert | ✅ |
| Promotion/coupon động lưu DB, versioning, deactivate = version mới | ✅ |
| Multi-tenant theo shop: ngưỡng, trần giảm giá, branding, bảng riêng/fallback | ✅ |
| Risk/velocity kiểu CEP rút gọn (tín hiệu đầu vào + đếm execution 1h) | ✅ |
| API: quote, order evaluate, catalog, decision-table CRUD/execute, rule-definitions CRUD/version, executions, health, Swagger | ✅ |
| PDF: invoice, quotation, decision-report (trace table), branding tenant | ✅ |
| Test: unit rule + decision table (Testing package assertions), integration API + PDF | ✅ |
| Docker + Compose, seed demo, README tiếng Việt | ✅ |

## Phase 2 — Studio UX (ĐÃ BUILD 2026-12-21) + phần còn lại

Đã build: **Muonroi Studio** (`/studio.html`) — Workflow Designer kéo thả +
chế độ từng bước (mẫu pricing/CRUD/campaign/blank, nhánh Đúng/Sai),
CRUD sandbox chạy quy tắc đã xuất bản thật trên `/api/dynamic/{entity}`,
campaign mô phỏng/chạy (coupon + outbox, không gửi thật), PDF Designer
theo vùng kiểu Report Designer render PDF thật, hướng dẫn tiếng Việt cho
người không biết kỹ thuật + demo 1 chạm. Kích hoạt license qua env
(`MUONROI_LICENSE_JSON`/`MUONROI_LICENSE_PUBLIC_KEY`); package thương mại
`RuleEngine.Runtime.Web` + `DecisionTable.Web` đã tích hợp có điều kiện
(`MUONROI_ENABLE_LICENSED_WEB=true` + license hợp lệ + ApiKey).
Chưa tích hợp: UI rule-components npm (cần activation JWT cho frontend),
`Pdf.Enterprise` (cần Governance.Enterprise + quota/metering wiring).
Trạng thái từng component: `GET /api/studio/capabilities`.

Phần phase 2 gốc còn lại (kế hoạch):

1. **Dynamic ruleset bằng Muonroi.RuleEngine.Runtime**: thay/bổ sung promotion store
   bằng `AddRuleEngineStore` (file-backed, version + active + hot-reload trong process),
   endpoint dry-run ruleset JSON, FEEL rule adapter cho campaign không cần deploy.
   Điểm cắm: `CouponPromotionRule` và API `rule-definitions` giữ nguyên contract.
2. **Decision table nâng cao**: import/export DMN 1.3 + Excel, overlap/gap report khi
   upsert (detector đã đăng ký sẵn trong DI), hit policy Collect cho cộng dồn khuyến mãi,
   bảng theo tenant đầy đủ (hiện tại fallback bảng default).
3. **CEP thật**: `Muonroi.RuleEngine.CEP` cho pattern velocity/coupon-abuse/failed-payment
   theo cửa sổ thời gian thực, đẩy sự kiện vào risk score thay cho tín hiệu tĩnh.
4. **Observability**: OpenTelemetry (Activity/telemetry engine đã phát sẵn),
   `AddRuleEngineTracing` + `IRuleTraceStore` tự implement trên SQLite/Postgres,
   dashboard theo tenant/decision.
5. **PDF nâng cao**: Scriban template (`Muonroi.Templating.Scriban`) cho shop tự sửa mẫu,
   `[PdfTemplate]` typed renderer, DesignSystem.Default khi package lên NuGet,
   hoá đơn nhiều trang + phụ lục trace, chữ ký số nếu cần (Enterprise — thương mại).
6. **AuthZ + quota**: API key/JWT theo tenant, quota tracker của engine
   (concurrent/rule-evaluations) — lưu ý đăng ký governance kích hoạt license guard.
7. **Postgres**: chuyển EF provider; cân nhắc `AddMRuleEngineWithPostgres`
   (approval workflow + canary rollout + RLS) khi có nhu cầu governance thật.

## Phase 3 — Automation + Agent/AI + Logging (ĐÃ BUILD 2026-12-21)

Đã build theo lựa chọn “webhook + cron + HTTP node + lịch sử chạy từng bước”
để thu hẹp GAP với n8n, cộng tạo workflow từ đầu, Agent API/AI builder và
Muonroi IMLog:

- Node `webhook-trigger` (URL riêng theo workflow, secret tuỳ chọn, cap 256 KB),
  `schedule-trigger` (lựa chọn tiếng Việt → cron 5 trường, múi giờ Asia/Bangkok,
  hosted service 30 giây, chống chạy trùng bằng cách ghi next-run trước),
  `http-request` (thật, retry/timeout/continue-on-error, SSRF guard + kiểm tra
  redirect từng chặng, `{{env:...}}` cho bí mật).
- Lịch sử chạy từng bước `WorkflowRun`/`WorkflowStepRun` (webhook/lịch/chạy tay/
  campaign/CRUD), tab Lịch sử chạy, giữ 200 lần/workflow, bí mật bị che.
- Tạo workflow từ đầu: wizard 3 bước, canvas trống có hướng dẫn, palette nhóm
  theo mục đích + tìm kiếm, Workflow của tôi (mở/nhân bản/đổi tên/xoá),
  validation dùng chung chỉ đúng node/field.
- Agent API (`/api/agent/*`, `AgentApiKey`, manifest sinh từ `NodeCatalog`,
  nháp mặc định + Audit + rate limit) và AI builder trong Studio
  (`AI_API_KEY`/`AI_BASE_URL`/`AI_MODEL`, validate + 1 vòng sửa, không tự xuất bản).
- Logging Muonroi `IMLog<T>` + ECS console + masking + correlation id +
  nhật ký trong Studio (ring buffer 500 dòng). Icon emoji thay bằng SVG line icon.
- Giới hạn còn lại: lịch cần máy chủ thức/một instance; DNS rebinding TOCTOU;
  log chưa shipping/lưu dài hạn; chưa loop/merge/sub-workflow/expression editor
  như n8n; connector dựng sẵn (Slack/Gmail/Sheets) chưa có — HTTP node là đường vòng.

## Phase 4 — Advanced / đánh giá riêng

- Package thương mại `.Web` (Rule Studio UI, SignalR hot-reload cross-node) —
  chỉ khi có license; API hiện tại đã tương thích về mặt khái niệm.
- `RuleEngine.NRules` cho suy luận forward-chaining (gợi ý sản phẩm, cấu hình bundle).
- `RuleEngine.Proliferation` sinh rule tự động từ scenario — cần PoC đánh giá độ chín.
- Redis notifier (`Caching.Redis`) khi scale nhiều node.
- Mediator pipeline (`Muonroi.Mediator`) bọc use-case pricing khi hệ thống lớn lên.

## Loại trừ có chủ đích (và lý do)

| Hạng mục | Lý do |
|---|---|
| `Muonroi.Rules` (FEEL cũ) | Deprecated; FEEL thật nằm trong DecisionTable |
| DecisionTable.Web / Runtime.Web / Pdf.Enterprise | Thương mại, cần license proof mới start được |
| EF store decision-table của thư viện | Chỉ Postgres/SqlServer, DbContext internal, không có SQLite |
| Hit policy CollectSum/Min/Max/Count, OutputOrder | Enum có nhưng executor chưa implement |
| Governance/license stack | Kích hoạt premium gate; phase 1 giữ OSS thuần |

## Rủi ro & điểm chưa rõ

- **README drift** (RESEARCH.md mục 1): mọi tích hợp mới phải đọc code/sample trước.
- **Bug source generator** (`Dependencies=[IMLog]`) và **yêu cầu SDK 9**: đã có
  workaround + pin, nhưng cần theo dõi bản vá của thư viện để bỏ adapter.
- Package `3.0.0` còn trẻ: API có thể đổi; pin version chặt, nâng cấp có test bảo vệ.
- FEEL cell khớp theo vị trí: sửa bảng qua API phải giữ thứ tự cell = thứ tự cột;
  validator bắt được một phần, chưa bắt hết lỗi thứ tự.
- PDF policy fail-loud với CSS ngoài subset: template mới phải test render thật,
  và nhớ config `AllowModernLayout` theo content root/env.

## Bổ sung kế hoạch từ nghiên cứu sâu

- **Licensing gate**: trước production phải chốt posture với Muonroi (xem RESEARCH.md mục 6);
  demo hiện tại không đăng ký governance nên chạy OSS thuần.
- **UI engine** (`muonroi-ui-engine`): xem mục riêng trong RESEARCH.md/PLAN.md sau khi
  nghiên cứu xong package OSS (`@muonroi/ui-engine-core/react`, `Muonroi.Ui.Engine.Mvc`)
  so với bề mặt thương mại (flow designer, decision-table widget, SignalR sync).
  UI hiện tại khai báo manifest màn hình (`uiManifest`) + adapter layer để thay renderer sau.
- **Authoring manifest** của Core (`IRuleAuthoringManifestProvider`) là hợp đồng dữ liệu
  cho rule-builder UI phase 2: catalog endpoint hiện tại là bước đệm tương thích.
- **Proliferation** (AI sinh scenario kiểm thử rule) là ứng viên phase 2/3 khác biệt nhất
  sau khi rule ổn định; ưu tiên Ollama local để tự host, không phụ thuộc API trả phí.

## UI architecture — quyết định cuối phase 1

- Dùng **manifest-driven own UI + adapter layer** (wwwroot tĩnh, serve bởi ASP.NET,
  không Node runtime trong container, hợp Render Free 512 MB).
- Server implement contract OSS của Muonroi UI Engine: manifest v2 + catalog
  rules/bindings/graph (xem RESEARCH.md mục 7). Đây là bề mặt "adapts well"
  thật sự: ruleBindings/catalog descriptor khớp rule/dependency/hookPoint.
- Không dùng `Muonroi.Ui.Engine.Mvc@0.1.0` (không DI/route, net9-only, giá trị ~0),
  không dùng React/Angular adapter (chỉ bọc component thương mại).
- Phase 2 khi có license: lazy-load `@muonroi/ui-engine-rule-components` chỉ ở
  màn decision-table/trace/flow qua `componentRegistry.bundleUrl`, thay widget
  `decision-table`/`rule-trace-viewer`/`rule-result-panel` bằng thẻ `mu-*`,
  thêm adapter endpoint cho history/diff/trace query của chúng; ngân sách bundle
  15 MB (gzip/brotli + cache). Hỏi tác giả về demo license trước khi hứa hẹn.
