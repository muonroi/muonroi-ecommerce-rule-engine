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

## Test

```bash
dotnet test
```

Unit test rule + decision table, integration test API (quote/order/catalog/
promotion/execution) và PDF (200, `application/pdf`, bắt đầu `%PDF`).

## Giới hạn đã biết

- Chưa có auth: API admin (sửa bảng/coupon) đang mở — thêm API key/JWT trước khi public.
- Decision table lưu JSON trong SQLite của app (store EF của thư viện chỉ hỗ trợ
  Postgres/SqlServer); hit policy dùng `First` (một số policy khác chưa được executor implement).
- CEP/Runtime dynamic ruleset/package thương mại `.Web`: xem lộ trình ở `docs/PLAN.md`.
- Template PDF viết tay theo subset CSS engine hỗ trợ; dữ liệu người dùng được escape.
