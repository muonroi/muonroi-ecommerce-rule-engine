# Deploy / Hosting — demo miễn phí trên Render

Repo: **muonroi/muonroi-ecommerce-rule-engine**. App có web UI tại `/`,
Swagger tại `/swagger`, health tại `/health`, đọc `PORT` từ môi trường,
cấu hình qua biến môi trường, Dockerfile multi-stage chạy non-root.

> Tài liệu này chuẩn bị sẵn mọi thứ để deploy; việc connect tài khoản Render/GitHub
> và bấm deploy do chủ repo thực hiện. Giới hạn free-tier dưới đây kiểm tra
> ngày **2026-12-21** và có thể thay đổi — xem trang pricing của nền tảng để chắc chắn.

## Render Free (khuyến nghị cho demo)

Giới hạn gói free (2026-12-21): **512 MB RAM, 0.1 CPU**, spin down sau
**15 phút** không có traffic (lần truy cập đầu sau đó chờ wake khoảng **1 phút**),
**750 instance-hours/tháng**, filesystem **ephemeral** (không persistent disk),
không cần thẻ tín dụng cho free web service.

App đã tối ưu cho profile này: workstation GC + `DOTNET_GCHeapHardLimit=256MB`
trong Dockerfile, SQLite ở `/tmp`, seed demo idempotent khi khởi động
(shop/coupon/decision table tự tạo lại sau mỗi lần spin down/redeploy;
lịch sử execution và sửa đổi admin sẽ reset — chấp nhận được cho demo).

### Các bước deploy từ GitHub

1. Đăng nhập [Render](https://render.com) bằng GitHub, cấp quyền truy cập repo
   `muonroi/muonroi-ecommerce-rule-engine`.
2. **New → Blueprint**, chọn repo. Render đọc `render.yaml` ở root:
   Docker web service, plan `free`, region Singapore, health check `/health`,
   `autoDeploy: true` (push lên `main` là tự deploy lại).
3. Kiểm tra env vars Render tạo sẵn: `ConnectionStrings__AppDb` (SQLite `/tmp`),
   `PdfConfigs__Policy__AllowModernLayout=true`, `Logging__LogLevel__Default=Warning`,
   `ApiKey` tự sinh (xem giá trị trong Dashboard → Environment; dùng header
   `X-Api-Key` khi gọi endpoint admin).
4. **Apply / Deploy**. Lần build đầu mất vài phút (build .NET trong Docker).
5. Mở URL `https://muonroi-ecommerce-rule-engine.onrender.com` (tên có thể khác
   nếu trùng): web UI ở `/`, Swagger ở `/swagger`, kiểm tra nhanh `/health`.
6. Lưu ý lần mở đầu sau 15 phút idle: chờ khoảng 1 phút để instance wake.

### Nâng cấp DB bền (tuỳ chọn)

Đặt `ConnectionStrings__AppDb` thành Postgres connection string
(`Host=...;Database=...;Username=...;Password=...;SSL Mode=Require`) —
app tự chuyển provider EF Core sang Npgsql, schema tự tạo + seed khi khởi động.
Render Postgres free hết hạn sau 30 ngày (2026-12-21); Neon/Supabase free tier
là lựa chọn thay thế phổ biến cho demo dài hạn.

### Điểm có thể chậm trên 0.1 CPU / 512 MB

- Wake từ spin-down + JIT lần đầu: request đầu tiên chậm (đã nêu ở trên).
- Render PDF hoá đơn/báo cáo: engine thuần managed, file mẫu ~80 KB/1 trang;
  trên 0.1 CPU có thể mất vài giây. Báo cáo trace nhiều rule/đơn nhiều dòng
  sẽ nặng hơn — tránh PDF hàng loạt trên gói free.
- Decision table execute lần đầu nạp FEEL evaluator: chậm hơn các lần sau.
- Swagger UI tải asset lần đầu hơi nặng; API/UI chính nhẹ.

## Google Cloud Run (thay thế)

Free tier request-based (2026-12-21): khoảng 180k vCPU-giây, 360k GiB-giây và
2M request/tháng; **cần tài khoản GCP có billing** (thẻ) dù dùng trong hạn mức free.
Deploy bằng cùng Dockerfile:

```bash
gcloud run deploy muonroi-rule-engine --source . --region asia-southeast1 \
  --allow-unauthenticated --memory 512Mi --cpu 1 \
  --set-env-vars "PdfConfigs__Policy__AllowModernLayout=true,ApiKey=<bí-mật>"
```

Cloud Run inject `PORT` (app đã đọc), filesystem cũng ephemeral như Render free.

## Fly.io / VPS

- Fly.io: `fly.toml` có sẵn (volume `/data` cho SQLite bền, health check).
  `fly launch --no-deploy && fly volumes create rule_engine_data --size 1 && fly deploy`.
  Kiểm tra chính sách free/trial hiện tại của Fly trước khi dùng.
- VPS/Docker thuần:

```bash
docker compose up -d --build        # UI: http://<ip>:8080
# hoặc:
docker build -t muonroi-rule-engine .
docker run -d -p 8080:8080 -e ApiKey=<bí-mật> -v rule-engine-data:/data \
  -e ConnectionStrings__AppDb="Data Source=/data/muonroi-rule-engine.db" \
  muonroi-rule-engine
```

Đặt reverse proxy (Caddy/Nginx) + HTTPS phía trước khi public.

## Biến môi trường

| Biến | Mặc định | Ý nghĩa |
|---|---|---|
| `PORT` | 8080 trong Docker | Cổng bind `0.0.0.0:$PORT` (host inject) |
| `ConnectionStrings__AppDb` | SQLite `/tmp/...` trong Docker | SQLite path hoặc Postgres connection string |
| `PdfConfigs__Policy__AllowModernLayout` | `true` | Bật flexbox cho template PDF |
| `ApiKey` | trống = tắt (local) | Khi set: `POST/DELETE /api/rule-definitions`, `PUT /api/decision-tables/*` cần header `X-Api-Key` |
| `Logging__LogLevel__Default` | Information | `Warning` trên Render free cho nhẹ log |
| `MUONROI_LICENSE_JSON` | trống = Free | Toàn bộ nội dung `license.json` dán vào (hoặc base64); không commit vào repo |
| `MUONROI_LICENSE_PUBLIC_KEY` | trống | Toàn bộ nội dung `public.pem` (PEM text hoặc base64) |
| `MUONROI_ACTIVATION_PROOF_JSON` | trống | Tuỳ chọn: activation proof nếu được cấp |
| `MUONROI_ACTIVATION_JWT` | trống | Tuỳ chọn: JWT cho UI component thương mại |
| `MUONROI_ENABLE_LICENSED_WEB` | `false` | `true` + license hợp lệ + `ApiKey`: bật `/api/v1/decision-tables`, `/api/v1/rule-engine/*` |

### Kích hoạt license trên Render

1. Render Dashboard → service → **Environment** → Add Environment Variable.
2. `MUONROI_LICENSE_JSON` = dán toàn bộ nội dung file `license.json`.
3. `MUONROI_LICENSE_PUBLIC_KEY` = dán toàn bộ nội dung file `public.pem`.
4. (Tuỳ chọn) `MUONROI_ENABLE_LICENSED_WEB=true` để bật endpoint thương mại;
   các endpoint này yêu cầu header `X-Api-Key` trùng env `ApiKey`.
5. Save → Render redeploy → kiểm tra `GET /api/license/status`
   (chỉ hiện tier/features/hạn, không lộ chữ ký). Không set license thì app
   vẫn chạy Free bình thường.

Bảo mật demo public: giữ `ApiKey` bật; pricing/PDF đang mở để UI demo dùng được —
bảo vệ thêm nếu đưa dữ liệu thật. CORS mở mọi origin cho demo.
