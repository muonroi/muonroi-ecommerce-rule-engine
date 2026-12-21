# Muonroi E-commerce Pricing Rule Engine

Repo: [muonroi/muonroi-ecommerce-rule-engine](https://github.com/muonroi/muonroi-ecommerce-rule-engine) — demo host miễn phí trên Render, xem [DEPLOY.md](DEPLOY.md).

Nền tảng quyết định giá/đơn hàng e-commerce xây trên
[Muonroi Building Block](https://github.com/muonroi/muonroi-building-block):
**Rule Engine** (rule C# biên dịch + source generator + decision table FEEL +
promotion động + multi-tenant + audit trace) và **PDF Engine**
(hoá đơn / báo giá / báo cáo quyết định giá).

- Nghiên cứu thư viện: [`docs/RESEARCH.md`](docs/RESEARCH.md)
- Kế hoạch theo phase: [`docs/PLAN.md`](docs/PLAN.md)

## Kiến trúc

```
ASP.NET Core API ─► PricingService ─► RuleOrchestrator<OrderContext> (Muonroi.RuleEngine.Core)
  ├─ CART_VALIDATION → STOCK_ELIGIBILITY → CUSTOMER_TIER
  ├─ LOYALTY/SEASONAL/FIRST_ORDER_DISCOUNT   ([MExtractAsRule] source-generated)
  ├─ DECISION_TABLE_PRICING                 (FEEL: discount/shipping/tax tables)
  ├─ COUPON_PROMOTION                       (promotion động trong DB, versioned)
  ├─ RISK_ASSESSMENT                        (velocity/coupon-abuse/high-value)
  └─ FINAL_PRICING ─► approve | review | reject + reasons + trace từng rule
EF Core + SQLite: shops (tenant), promotions, decision tables, execution audit
Muonroi.Pdf: invoice / quotation / decision-report PDF, branding theo shop
```

## Yêu cầu

- **.NET 9 SDK trở lên để build** (app target `net8.0`). Lý do:
  `Muonroi.RuleEngine.SourceGenerators 3.0.0` build với Roslyn 4.13; SDK .NET 8
  lặng lẽ bỏ qua generator khiến rule generated biến mất. `global.json` đã pin việc này.
- Hoặc chỉ cần Docker.

## Chạy local

```bash
dotnet run --project src/MuonroiRuleEngine.Api
# API: http://localhost:5000 (theo launchSettings/ASPNETCORE_URLS), Swagger: /swagger
```

DB SQLite `muonroi-rule-engine.db` tự tạo + seed: 2 shop (`default`, `fashion-shop`),
coupon `WELCOME10`, `SALE20`, `FREESHIP`, `VIPONLY`, `FASHION15`,
3 decision table `discount-pricing`, `shipping-pricing`, `tax-pricing`.

> Lưu ý PDF: config `PdfConfigs:Policy:AllowModernLayout` đọc theo content root.
> Chạy bằng `dotnet run --project ...` (như trên) hoặc set env
> `PdfConfigs__Policy__AllowModernLayout=true` khi chạy DLL trực tiếp.

## Web UI & Hosting

Mở `http://localhost:5000/` để dùng giao diện web: chọn kịch bản demo
(VIP + coupon / hết hàng / coupon abuse / fashion shop), bấm đánh giá để xem
decision + bảng giá + rule trace, tải hoá đơn/báo giá/báo cáo PDF,
xem decision table và rule catalog. Swagger ở `/swagger`.

### Muonroi Studio — kéo thả, không cần lập trình (`/studio.html`)

Mở Studio và chọn một việc (mỗi việc có ví dụ 1 dòng + nút **Thử ngay**), hoặc **Tạo workflow mới** từ canvas trống, hoặc **Mô tả bằng lời** để AI/agent dựng giúp:
**Tạo quy tắc cho dữ liệu** (vd chặn sản phẩm giá âm), **Chạy campaign**
(vd tặng coupon khách VIP), **Thiết kế PDF** (kéo thả hoá đơn theo vùng),
**Tính giá đơn hàng**. Có hướng dẫn 5 bước ngay trên trang (nút `?` mở lại),
mọi quy trình đọc thành câu tiếng Việt, JSON chỉ nằm trong mục "Nâng cao".

- **Workflow Designer**: mẫu Tính giá / Quy tắc CRUD / Campaign / Automation webhook / Theo lịch / Trống, kèm wizard tạo mới 3 bước và danh sách **Workflow của tôi** (mở/nhân bản/đổi tên/xoá, nhãn “Agent tạo”).
  Kéo bước từ palette lên canvas hoặc dùng chế độ **Từng bước** (danh sách
  đánh số, nút ＋ chèn bước, kéo để đổi thứ tự) — hai chế độ dùng chung một
  graph. Bước điều kiện rẽ nhánh **Đúng/Sai**. Bấm **Chạy thử** để xem từng
  bước sáng lên kèm kết quả. Lưu nháp / xuất bản có version.
- **Dữ liệu của tôi (CRUD sandbox)**: bảng + form tự sinh cho Sản phẩm /
  Khách hàng / Đơn hàng / Khuyến mãi. Quy tắc CRUD đã **xuất bản** chạy thật
  khi thêm/sửa/xoá: bước "trước khi lưu" có thể chặn (báo lỗi tiếng Việt)
  hoặc biến đổi dữ liệu (vd giá điện tử +5%); mọi lần chạy hiện trace.
- **Campaign**: chọn nhóm khách (hạng, tổng chi tiêu, ngày mua gần nhất),
  **Chạy thử** xem số khách khớp + chi phí ước tính, **Chạy campaign** tạo
  coupon thật trong DB và ghi thông báo vào **Hộp thư đi** (outbox) —
  *không gửi email/SMS thật*.
- **Thiết kế PDF (kiểu Report Designer)**: trái = danh sách trường dữ liệu +
  hộp công cụ, giữa = 5 vùng (Đầu báo cáo / Đầu trang / Chi tiết /
  Cuối báo cáo / Cuối trang) kéo thả control, phải = thuộc tính
  (nội dung/biểu thức `{{customer.name}}`, cỡ chữ, màu, căn lề, điều kiện
  hiển thị theo kết quả rule) + xem trước **PDF thật** bằng Muonroi Pdf
  engine. Lưu mẫu có version theo shop. Lưu ý trung thực: bố cục theo vùng
  (flow layout HTML/CSS), không phải định vị tuyệt đối từng pixel như
  DevExpress; QR/logo là placeholder.

Deploy lên Fly.io / Render / VPS: xem [`DEPLOY.md`](DEPLOY.md)
(có sẵn `fly.toml`, `render.yaml`, Dockerfile, docker-compose;
app đọc `PORT`, bảo vệ endpoint admin bằng env `ApiKey` khi public).

## Chạy Docker

```bash
docker compose up --build
# API: http://localhost:8080, Swagger: http://localhost:8080/swagger
```

## Endpoint

| Method | Đường dẫn | Mô tả |
|---|---|---|
| GET | `/health` | Health check |
| POST | `/api/pricing/quote` | Báo giá: decision + giá + reasons + trace |
| POST | `/api/orders/evaluate` | Đánh giá đơn: approve/review/reject |
| GET | `/api/rules/catalog` | Danh mục rule (gồm rule source-generated) |
| GET | `/api/decision-tables?tenantId=` | Liệt kê decision table |
| PUT | `/api/decision-tables/{id}?tenantId=` | Tạo/cập nhật bảng (validate + tăng version) |
| POST | `/api/decision-tables/{id}/execute` | Chạy thử bảng với inputs |
| GET | `/api/rule-definitions?tenantId=` | Promotion/coupon hiện hành |
| POST | `/api/rule-definitions` | Tạo promotion hoặc version mới (áp dụng ngay) |
| GET | `/api/rule-definitions/{code}/versions` | Lịch sử version của coupon |
| DELETE | `/api/rule-definitions/{code}` | Tắt coupon (tạo version inactive) |
| GET | `/api/executions?tenantId=&customerId=` | Lịch sử chạy (audit) |
| GET | `/api/executions/{id}` | Chi tiết một lần chạy (input/output/trace) |
| POST | `/api/pdf/invoice` | Hoá đơn PDF từ pricing request |
| POST | `/api/pdf/quotation` | Báo giá PDF |
| POST | `/api/pdf/decision-report` | Báo cáo quyết định giá PDF (kèm rule trace) |
| GET | `/studio.html` | Muonroi Studio (workflow + CRUD + campaign + PDF designer) |
| GET | `/api/studio/workflow-templates` | 4 mẫu quy trình (pricing/crud/campaign/blank) |
| POST | `/api/studio/workflows/simulate` | Mô phỏng quy trình tính giá (graph + giỏ hàng) |
| POST | `/api/studio/workflows/simulate-generic` | Chạy thử quy tắc CRUD/campaign với dữ liệu mẫu |
| POST | `/api/studio/campaigns/simulate` · `/run` | Ước tính / chạy campaign (coupon + outbox) |
| GET/POST | `/api/studio/workflows` (+`/versions`) | Lưu nháp/xuất bản quy trình, versioned |
| GET/POST | `/api/studio/pdf-templates` (+`/versions`) | Mẫu PDF versioned theo tenant |
| POST | `/api/studio/pdf-templates/preview` · `/render` | Render PDF thật từ mẫu nháp hoặc đã lưu |
| GET | `/api/studio/outbox` | Hộp thư đi (thông báo/campaign — không gửi thật) |
| GET | `/api/studio/capabilities` | Trạng thái license + component (OSS/thương mại) |
| GET/POST/PUT/DELETE | `/api/dynamic/{entity}[/{id}]` | CRUD sandbox: products/customers/orders/promotions |
| GET | `/api/license/status` | Tier/features/hạn license (không lộ chữ ký/khoá) |
| POST | `/api/hooks/{workflowKey}` | Webhook công khai (token + secret tuỳ chọn), chạy workflow đã xuất bản |
| GET | `/api/studio/runs` · `/api/studio/runs/{id}` | Lịch sử chạy từng bước (ran/skipped/error) |
| POST | `/api/studio/runs/manual` | Chạy thật ngay với dữ liệu mẫu (ApiKey nếu đã đặt) |
| PUT/DELETE/POST | `/api/studio/workflows/{id}/rename` · `/{id}` · `/{id}/duplicate` | Đổi tên / xoá / nhân bản workflow |
| GET | `/api/agent/manifest` | Agent API: tài liệu khám phá cho AI agent (X-Api-Key) |
| POST | `/api/agent/workflows/validate` · `/workflows` | Agent kiểm tra / tạo workflow (mặc định nháp) |
| GET/POST | `/api/agent/workflows[/{id}]` · `/{id}/simulate` · `/{id}/run` · `/api/agent/runs/{id}` | Agent đọc/chạy thử/chạy thật/xem lịch sử |
| GET/POST | `/api/studio/ai/status` · `/api/studio/ai/build-workflow` | AI dựng workflow từ mô tả tiếng Việt (cần `AI_API_KEY`) |
| GET | `/api/studio/logs?level=&q=&take=` | Nhật ký hệ thống trong bộ nhớ, đã che bí mật (ApiKey nếu đã đặt) |

## Ví dụ

Đơn VIP 600 USD, coupon `WELCOME10` → giảm hạng 15% + decision table 5% +
loyalty 5% = 25%, coupon chạm trần 50, freeship, thuế 8% → **tổng 432.00, approve**:

```bash
curl -X POST http://localhost:5000/api/pricing/quote -H 'Content-Type: application/json' -d '{
  "tenantId": "default",
  "customer": {"id":"c1","name":"An Nguyen","tier":"vip","loyaltyYears":6},
  "items": [{"sku":"SKU1","name":"Laptop","category":"electronics","unitPrice":600,"quantity":1,"stock":5}],
  "couponCode": "WELCOME10", "region": "VN-HCM", "country": "VN"
}'
```

Response gồm `decision`, `subtotal`, `totalDiscountRate`, `discountAmount`,
`couponDiscountAmount`, `shippingFee`, `taxAmount`, `grandTotal`, `reasons[]`,
`facts{}`, `trace[]` (từng rule: pass/fail, lỗi, thời gian), `executionId`, `durationMs`.

Hoá đơn PDF:

```bash
curl -X POST http://localhost:5000/api/pdf/invoice -H 'Content-Type: application/json' \
  -d @order.json -o invoice.pdf
# Header X-Pdf-Page-Count, X-Execution-Id; mẫu sẵn: samples-output/invoice-sample.pdf
```

Kịch bản demo khác: hết hàng (`stock < quantity`) → `reject`;
`ordersLastHour`/`failedPayments24h`/`couponUses24h` cao hoặc đơn giá trị lớn → `review`;
shop `fashion-shop` có ngưỡng/trần giảm giá/branding riêng.

## Thêm rule mới

Cách 1 — rule viết tay (đủ sức mạnh, inject được service):

```csharp
[RuleGroup("pricing")]
public sealed class MyRule : IRule<OrderContext>
{
    public string Code => "MY_RULE";
    public int Order => 45;
    public IReadOnlyList<string> DependsOn => ["CUSTOMER_TIER"];
    public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
    {
        facts.Set("myFact", 123);
        Reasons.Add(facts, "Lý do hiển thị cho người dùng.");
        return Task.FromResult(RuleResult.Passed());
    }
}
```

Đăng ký tự động qua `AddRulesFromAssemblies`. Nhớ thêm `Code` vào `DependsOn`
của `FINAL_PRICING` nếu rule sau cần fact của nó.

Cách 2 — source generator cho rule tính toán đơn giản:

```csharp
[MExtractAsRule("MY_DISCOUNT", Order = 38, DependsOn = ["CART_VALIDATION"])]
public decimal MyDiscount(OrderContext ctx) => ctx.Customer.IsFirstOrder ? 0.02m : 0m;
// Kết quả ở FactBag["MY_DISCOUNT:result"]. Cần adapter như LoyaltyDiscountRule
// vì bug metadata của generator 3.0.0 — xem docs/RESEARCH.md mục 2.3.
```

Cách 3 — không deploy: tạo promotion qua `POST /api/rule-definitions`
hoặc sửa decision table qua `PUT /api/decision-tables/{id}`
(cell FEEL: `>= 1000`, `"vip"`, `-` wildcard; **thứ tự cell phải khớp thứ tự cột**).

## Phase 3 — Automation: webhook, lịch, gọi API, lịch sử chạy

Thu hẹp khoảng cách với n8n ở phần automation, vẫn giữ thế mạnh rule nhúng:

- **Nhận webhook** (`webhook-trigger`): xuất bản để nhận địa chỉ riêng
  `POST /api/hooks/{workflowKey}` (khoá không đoán được, ổn định qua các version;
  tuỳ chọn header `X-Webhook-Secret`). JSON cấp 1 thành dữ liệu đầu vào (facts),
  lồng nhau thành chuỗi JSON; tối đa 256 KB. Trong Studio có nút sao chép địa chỉ
  và **Gửi thử dữ liệu mẫu**.
- **Chạy theo lịch** (`schedule-trigger`): chọn bằng tiếng Việt (mỗi X phút /
  mỗi giờ / hằng ngày / hằng tuần, giờ Việt Nam), hệ thống lưu cron 5 trường và
  hiện lần chạy tới. Bộ hẹn giờ nền kiểm tra mỗi ~30 giây, ghi lần chạy trước khi
  thực thi để không chạy trùng. *Giới hạn trung thực:* Render Free ngủ khi rảnh
  nên lịch chỉ chạy khi máy chủ đang thức; chạy đều 24/7 cần gói trả phí hoặc
  dịch vụ ping bên ngoài. Giả định một instance duy nhất.
- **Gọi API bên ngoài** (`http-request`): GET/POST/PUT/DELETE, chèn dữ liệu bằng
  chip (không cần gõ cú pháp), header/body, timeout tối đa 30 giây, thử lại 0–3
  lần, tuỳ chọn tiếp tục khi lỗi. Kết quả vào `httpStatus`/`httpBody`/`http_<trường>`.
  **Chống SSRF:** chỉ http/https công khai — localhost, IP riêng/link-local
  (gồm metadata cloud 169.254.169.254) bị chặn sau khi phân giải DNS, redirect
  được kiểm tra lại từng chặng. Đặt `HttpNode:AllowPrivateTargets=true` chỉ khi
  chạy local. Bí mật dùng `{{env:TEN_BIEN}}` đọc từ biến môi trường máy chủ,
  không lưu vào workflow/lịch sử.
- **Lịch sử chạy từng bước** (tab **Lịch sử chạy**): mọi lần chạy thật — webhook,
  lịch, bấm **Chạy thật ngay**, campaign, quy tắc CRUD — đều ghi lại từng bước
  đã chạy/bỏ qua/lỗi kèm thời lượng, dữ liệu đầu vào/ra (bí mật bị che).
  Giữ 200 lần gần nhất mỗi workflow.
- **Tạo từ đầu**: wizard 3 bước (tên → cách bắt đầu → trống/mẫu), canvas trống có
  hướng dẫn, palette nhóm theo mục đích + tìm kiếm, validation chỉ đúng bước lỗi,
  form dữ liệu mẫu dạng dòng tên/giá trị (không cần JSON).

## Agent API & AI builder — người dùng không cần biết cú pháp

Hai đường để AI dựng workflow giúp người không biết lập trình:

**1. Agent bên ngoài (không cần khoá AI trong app, chỉ cần `AgentApiKey`).**
Admin đặt biến môi trường `AgentApiKey` (chuỗi bí mật tự chọn; nếu không đặt sẽ
dùng `ApiKey` sẵn có; cả hai đều trống thì Agent API trả 503 — không bao giờ mở).
Agent (Muse, ChatGPT, trợ lý nội bộ…) đọc manifest rồi tạo workflow:

```bash
curl -H "X-Api-Key: $AGENT_KEY" https://<host>/api/agent/manifest
curl -X POST -H "X-Api-Key: $AGENT_KEY" -H "Content-Type: application/json" \
  -d '{"name":"Thông báo đơn lớn","graph":{...},"publish":false}' \
  https://<host>/api/agent/workflows
```

Manifest chứa danh mục node đầy đủ (nhãn tiếng Việt, config bắt buộc, ví dụ),
luật validation và 2 graph mẫu — sinh từ cùng `NodeCatalog` mà engine/validation
dùng. Workflow agent tạo **mặc định là bản nháp** để người dùng duyệt trong Studio
rồi xuất bản (chỉ xuất bản ngay khi gửi `publish:true`); có nhãn “Agent tạo” và
nhật ký Audit. Giới hạn 60 lần gọi/phút/IP. Trong Studio, mục
“Nhờ agent bên ngoài” có đoạn hướng dẫn sao chép sẵn để dán vào agent.

**2. AI trong app (cần `AI_API_KEY`).** Nút **Mô tả bằng lời — AI dựng giúp**:
viết tiếng Việt đời thường, AI dựng bản nháp trên canvas kèm giải thích từng bước
để kiểm tra trước khi lưu — không tự xuất bản. Cấu hình qua biến môi trường:
`AI_API_KEY` (bắt buộc để bật), `AI_BASE_URL` (mặc định
`https://api.openai.com/v1`; dùng Meta Model API thì `https://api.meta.ai/v1`),
`AI_MODEL` (mặc định `gpt-4o-mini`). Graph AI trả về được kiểm tra phía máy chủ;
có lỗi thì tự gửi lại một vòng để AI sửa. Chưa đặt `AI_API_KEY` thì UI nói thẳng
“Chưa bật AI trong app” kèm hướng dẫn — không giả lập bằng khớp từ khoá.

## Logging — Muonroi IMLog + nhật ký trong Studio

Backend dùng `Muonroi.Logging` (`IMLog<T>`) + formatter ECS console
(`Muonroi.Logging.Console`): mỗi dòng log là một JSON ECS cho Render Logs /
Kibana / Grafana, có hàng đợi bất đồng bộ và **che bí mật tự động**
(password/apiKey/token/Authorization/JWT… thành `***`). Cấu hình:
`Logging__LogLevel__Default=Information|Debug|Warning`,
`Logging__UseAsyncQueue=true|false`.

Log nghiệp vụ hiện có trả lời trực tiếp các câu hỏi vận hành:

- **Vì sao đơn bị duyệt tay/từ chối:** dòng `Pricing ... decision review/reject`
  kèm tổng tiền, điểm rủi ro và lý do.
- **Bước workflow nào chậm/lỗi:** dòng `Workflow run finished` (trigger, trạng
  thái, số bước, thời lượng, mã lần chạy) + từng bước ở mức Debug/Warning.
- **Webhook có tới không / lịch có chạy không:** dòng `Webhook received`
  (workflow, dung lượng, IP nguồn — không ghi nội dung) và `Schedule workflow fired`.
- **Ai tạo/chạy workflow:** dòng Audit `agent.workflow.create/publish/run`,
  `studio.workflow.publish`, `studio.campaign.run`.
- **API ngoài trả gì:** dòng `HTTP node call` chỉ ghi method + host + mã trạng thái
  (không header/body/bí mật); bị chặn SSRF cũng có dòng Warning riêng.
- Mọi request có `X-Correlation-Id` (nhận vào/trả ra) và một dòng
  `HTTP METHOD path -> status in Xms` (`/health` ở mức Debug).

Xem nhanh không cần Render dashboard: tab **Nhật ký hệ thống** trong Studio
(lọc mức độ, tìm kiếm, tự làm mới) đọc `GET /api/studio/logs` — 500 dòng gần
nhất trong bộ nhớ, đã che bí mật, bảo vệ bằng `ApiKey` khi đã đặt.
*Giới hạn:* bộ đệm trong bộ nhớ xoá khi máy chủ ngủ/khởi động lại; chưa có
log shipping/lưu trữ dài hạn hay tracing backend (OpenTelemetry là bước sau).

## Test

```bash
dotnet test
```

Unit test rule + decision table, integration test API (quote/order/catalog/
promotion/execution) và PDF (200, `application/pdf`, bắt đầu `%PDF`).

## License Muonroi (tuỳ chọn — app chạy Free khi không có)

Không set gì cả: app chạy bản Free/OSS đầy đủ Studio. Khi có license hợp lệ,
set biến môi trường (không bao giờ commit giá trị vào repo):

| Biến | Giá trị |
|---|---|
| `MUONROI_LICENSE_JSON` | Toàn bộ nội dung file `license.json` (hoặc base64 của nó) |
| `MUONROI_LICENSE_PUBLIC_KEY` | Toàn bộ nội dung file `public.pem` (PEM text, hoặc base64) |
| `MUONROI_ACTIVATION_PROOF_JSON` | (tuỳ chọn) activation proof nếu được cấp |
| `MUONROI_ACTIVATION_JWT` | (tuỳ chọn) JWT kích hoạt cho UI component thương mại |
| `MUONROI_ENABLE_LICENSED_WEB` | `true` để bật endpoint thương mại `.Web` (cần license hợp lệ + `ApiKey`) |

Kiểm tra tại `GET /api/license/status`. Chi tiết trạng thái tích hợp từng
package thương mại: `GET /api/studio/capabilities`. Lưu ý: governance chỉ
được đăng ký khi license hợp lệ tier Licensed trở lên — nếu đăng ký ở tier
Free, premium guard của thư viện sẽ chặn cả tính năng OSS.

## Giới hạn đã biết

- Auth ở mức demo: endpoint admin/mutation bảo vệ bằng env `ApiKey` khi đã đặt;
  Agent API bằng `AgentApiKey`. Chưa có tài khoản người dùng/JWT theo tenant.
- Lịch chạy giả định một instance và máy chủ đang thức (Render Free ngủ khi rảnh);
  HTTP node còn rủi ro DNS rebinding giữa lúc kiểm tra và lúc kết nối (chấp nhận
  cho demo; production nên ghim IP đã kiểm tra).
- Nhật ký trong Studio là bộ đệm bộ nhớ 500 dòng, không phải kho log dài hạn.
- Decision table lưu JSON trong SQLite của app (store EF của thư viện chỉ hỗ trợ
  Postgres/SqlServer); hit policy dùng `First` (một số policy khác chưa được executor implement).
- CEP/Runtime dynamic ruleset/package thương mại `.Web`: xem lộ trình ở `docs/PLAN.md`.
- Template PDF viết tay theo subset CSS engine hỗ trợ; dữ liệu người dùng được escape.
