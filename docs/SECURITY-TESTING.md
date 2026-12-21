# Muonroi Security Testing — áp vào demo

Ngày áp: 2026-12-21. Package verify thật trên NuGet + code
`muonroi-building-block`:

| Package | Version | License | Vai trò |
|---|---|---|---|
| `Muonroi.SecurityTesting` | 3.0.0 | Apache-2.0 | Scanner anatomy, static gate MSEC001–MSEC004, boundary runner 1-at-a-time, SARIF 2.1.0 |
| `Muonroi.SecurityTesting.Enterprise` | 3.0.0 | Commercial | 7-persona BOLA/BFLA/mass-assignment + IAST MSEC101–MSEC107, gate bởi capability `security.runtime_audit` (`ILicenseGuard`) |
| `Muonroi.AspNetCore` | 3.0.0 | Apache-2.0 | `AuthorizePermissionAttribute` (metadata khai báo auth cho MSEC001); Swashbuckle bump 6.9.0 → 8.1.4 để khớp transitive (NU1605) |

API thật đã dùng: `SecurityAuditOrchestrator.RunAuditAsync(ISecurityTestHostContext, MuonroiSecurityTestOptions)`,
`AddMuonroiSecurityTesting[Enterprise]`, `[MPublicEndpoint(reason)]`
(`Muonroi.Core.Abstractions.SecurityTesting`), `ISecurityDataSeeder`,
`SecurityEnterpriseLicenseGate`. Enterprise persona mint JWT building-block
(sub/tenant_id/permission claims) — demo dùng session JWT tự viết nên có
**PersonaAdapter** (`backend/tests/.../Security/PersonaAdapter.cs`) dịch
persona → session thật của 2 tenant seed + guest, expired → JWT demo hết hạn
đúng chữ ký, alg=none giữ nguyên, Agent API key chỉ gắn cho persona owner.

## Khai báo endpoint (MSEC001)

Auth của demo enforce trong action/middleware (session tươi từ DB, ApiKey
mutation gate, AgentApiKey, webhook secret) chứ không dùng `[Authorize]`,
nên khai báo nằm một chỗ ở `Security/SecurityEndpointDeclarations.cs`
(convention stamp `MPublicEndpoint`/`AuthorizePermission` vào endpoint
metadata — đúng chỗ scanner đọc). Endpoint mới chưa khai báo → MSEC001 fail
trong CI (fail-closed). Phân loại trung thực:

- **Public**: pricing/PDF/simulate, auth entry (register/login/guest/logout),
  catalog/contract/capabilities, billing plans, webhook (key khó đoán +
  secret constant-time), Payment webhook stub chuyển khoản/VNPay/MoMo (không mutate), health/info,
  và các **public-seed read** (anonymous chỉ đọc tenant seed
  default/fashion-shop; tenant riêng/guest bị TenantScope 401, session bị
  pin vào tenant của mình).
- **Auth-required**: admin/tenants/users/org-units, credentials vault,
  billing me/checkout/cancel/host, Agent API (`agent.api-key`),
  activation-token, logs, rule-depth mutations, studio save/duplicate/
  rename/delete/campaign-run/pdf-files, dynamic CRUD mutations.
  Mutation gate chỉ bật khi có `ApiKey` hoặc
  `Auth:RequireUserForMutations=true` (bản deploy có ApiKey; local
  zero-setup vẫn mở theo thiết kế cũ).

## Kết quả gate (Production posture, ApiKey+AgentApiKey bật)

- **MSEC001 PASS** — 126 endpoint đều có khai báo. Gate phát hiện thật:
  `AddControllers` tự quét controller của package tham chiếu
  (Runtime.Web/DecisionTable.Web FEEL evaluate anonymous, well-known…)
  dù licensed web đang tắt → đã lọc ApplicationPart chỉ giữ controller
  của app (+ licensed .Web khi `MUONROI_ENABLE_LICENSED_WEB=true` và có
  license). Swagger chỉ còn ở Development hoặc `Swagger:Enabled=true`
  (MSEC004).
- **MSEC002 PASS** — không bind `MEntity` trực tiếp / lộ entity nhạy cảm.
- **MSEC003 PASS không cần baseline** — 85 boundary mutation, 0 lỗi 5xx.
  7 finding tĩnh trước đây (pagination thiếu bounds, OrgUnit Name thiếu
  [Required]) đã sửa tại nguồn 2026-12-21 — [Range] trên tham số
  pagination, OrgUnitRequest thành class với [Required] Name — nên
  `security-baseline.json` nay rỗng. MSEC001/MSEC101–107 không baseline
  được (upstream chặn).
- **MSEC004 PASS** — không public Swagger ở Production, không deep-trace,
  tenant claim bắt buộc.

## Enterprise MSEC101–107 + license gate

Gate kiểm tra `HasFeature("security.runtime_audit")` hoặc tier Enterprise
hợp lệ. Phát hiện thật khi áp: `FreeModeLicenseGuard.HasFeature` trả
`true` cho mọi feature (để Free mode không vỡ pricing/PDF) → gate
Enterprise **pass cả ở tier Free**. Đã sửa: capability thương mại đã biết
resolve qua `LicenseCapabilityResolver.HasAccess(state, …)` với license
state thật; feature OSS/unknown vẫn permissive như cũ.

Local/CI không có license material → Enterprise plugin **throw
`SecurityTestingLicenseException`** (test khẳng định, không fake
LicenseState, không skip lặng). Đã chạy full audit thật in-process với
license Enterprise qua env (2026-12-21): 126 endpoint, 410 persona
probes, 220 IAST probes, 22 finding đều thuộc hai lớp
finding lệch mô hình đã được ghi rõ trong `EnterpriseSecurityTests`
(tenant-header mismatch: demo bỏ qua `X-Tenant-Id`, session tenant thắng;
endpoint session-only khai `dashboard.view` nhưng không enforce feature
permission) và được chứng minh an toàn bằng scenario tay.

Scenario tay (`ManualSecurityScenarioTests`, 20 test) phủ tương đương
MSEC101–107 + bề mặt riêng của demo: anonymous/expired/alg-none,
BFLA, cross-tenant BOLA (workflow/user), over-posting
tenant/role/edition (MSEC104), SSRF HTTP node (MSEC106: loopback,
169.254.169.254, RFC1918, localhost, file:// — bị chặn ở graph validator
và SSRF guard), vault/log/options/DB không lộ secret canary (MSEC107),
impersonation leo thang (tenant admin không được, host không nest/không
target host, phiên impersonate không có host power), webhook secret,
Agent key scope (session token không phải key), expression sandbox
Jint (process/require/constructor escape/while(true)), và **quota race**:
12 register song song tạo 6–12 user trên tenant Free cap 3 → đã sửa bằng
`Services/QuotaGate.cs` (semaphore serialize check+insert ở register,
admin create user, workflow save/duplicate; multi-instance cần DB lock).

## CI

`.github/workflows/ci.yml`: bước riêng
`Muonroi Security Testing gate` chạy
`FullyQualifiedName~MuonroiRuleEngine.Tests.Security` + upload SARIF
artifact (`SECURITY_SARIF_PATH`). Full backend test ở bước trước cũng đã
bao gồm security suite.

## Giới hạn

- Enterprise MSEC101–107 chưa chạy thật ở local vì không có license
  `security.runtime_audit`; chỉ chạy khi license env của bản deploy được
  cấp cho môi trường test. PersonaAdapter + seeder đã sẵn sàng.
- Revoked-token persona không được runner probe (demo không có
  `ITokenRevocationStore`); kill-switch tương đương là suspend
  user/tenant (ResolveFresh chặn ngay) — chưa có test riêng cho suspend
  giữa phiên trong suite này.
- Khai báo `AuthorizePermission` là metadata mô tả enforcement thật trong
  action/middleware, không phải policy `[Authorize]`; đổi enforcement mà
  quên sửa bảng khai báo thì MSEC001 không bắt được (MSEC101/manual bắt).
- Boundary runner chạy với ApiKey (trusted caller) để chạm validation;
  mutation biên có thể tạo dữ liệu trong DB test cô lập.
