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

## Vòng Waves 1-12 (2026-12-22, nhánh p7-e-security-enterprise)

Package mới: `Muonroi.AspNetCore` + `Muonroi.SecurityTesting`
+ `.Abstractions` + `.Enterprise` + `.Extensions.Muonroi`
3.1.0-dev pack từ muonroi-building-block `develop` **1d19d1b2**
(Waves 1-12: MSEC101-113, business-logic MSEC201-205, deep runtime
simulation MSEC301-313), đè lên feed 182ab6fa (xem
`docs/LOCAL-NUGET-FEED.md`); đã xoá NuGet cache 3.1.0-dev của đúng
5 package này trước khi rebuild (hash cache khớp hash feed).
Môi trường test cô lập in-process (SQLite tạm, Production posture),
không production. Lưu ý máy dev này: testhost .NET dual-mode IPv6 bị
transparent proxy bắt loopback — phải chạy
`DOTNET_SYSTEM_NET_DISABLEIPV6=1 dotnet test ...` mới connect được.

Kết quả (so vòng 2026-12-21: 126 endpoint / 410 persona / 220 IAST /
85 boundary, security suite 23/23):

- **OSS gate PASS, 0 finding**: 157 endpoint, 1037 boundary mutation,
  10 business-logic probe, 117 IAST sink probe, 0 lỗi 5xx.
- **Manual scenario 21/21** (thêm MSEC303 per-token revocation).
- **Deep simulation đầy đủ** (`MUONROI_SECURITY_FULL=1`,
  `FullEnterpriseAuditTests`): 524 flow chain, 1663 business-logic/
  simulation probe, 117 IAST, 1037 boundary, 0 5xx, SignalR 1 hub /
  0 method probed, gRPC/event/background-job discovered = 0 (demo
  không có các bề mặt đó). Persona probe = 0 vì **môi trường này
  không có license Enterprise** (`MUONROI_LICENSE_*` vắng mặt, tier
  Free thật): Enterprise plugin phase MSEC101-110 **chưa chạy**,
  chờ chạy lại khi có license env — deep-sim/business-logic/sink là
  phase OSS của orchestrator nên vẫn chạy đủ sâu, summary ghi rõ
  `EnterprisePlugin=disabled-unlicensed`.
- Finding deep-sim đầu tiên: 5× MSEC303 Critical post-revoke replay.
  Phân loại: `GET /api/api-keys` là khe thật ở tầng adapter/model
  (demo chưa có `ITokenRevocationStore`, persona revoked bị dịch
  thành session owner mới) → **đã sửa thật**: session token có
  `jti`, đăng ký `Muonroi.Auth` `TokenRevocationStore`
  (in-memory, single-instance; multi-instance cần Redis store),
  `TryValidate` reject jti đã revoke, logout revoke jti trình diện
  (ngoài SessionVersion revoke-all), PersonaAdapter dịch revoked
  persona thành demo session đã revoke jti. Sau sửa: finding
  api-keys hết, manual test chứng minh token revoke -> 401 ở
  `/api/auth/me` + `/api/api-keys`, session thứ hai vẫn 200.
  4 finding còn lại (capabilities, cep/status, rulesets,
  rulesets/versions) là **false-positive có dẫn chứng**: endpoint
  khai báo public (public-seed read), anonymous cũng 200, token
  revoke bị pin về tenant public `default` chứ không vào tenant
  của mình (manual test khẳng định) — ghi trong
  `IsDocumentedModelMismatch`, không baseline.
- Full backend: 293/297; 4 fail là `wwwroot` frontend chưa build
  trong worktree (gitignored) — có từ trước, không liên quan.

## Vòng chốt xanh Enterprise audit (wave15, 2026-12-22)

Audit licensed trên VPS (main `355fcf6`, lõi develop `81d2f6f3`) cho 337
finding, đa số false positive do SystemLogs (oracle lõi sửa riêng).
Phần thật thuộc demo đã xử lý (`Wave15EnterpriseFixTests`):

- **MSEC101×2 (agent manifest/list nhận RevokedToken) — sửa thật.**
  PersonaAdapter gắn AgentApiKey cho owner kể cả khi persona đã revoke.
  Nay adapter chỉ gắn key cho owner có session sống; đồng thời
  `AgentController.Guard` fail-closed: request trình Bearer session demo
  đã revoke/hết hạn/sai chữ ký thì 401 dù X-Api-Key đúng (agent thật chỉ
  gửi key, không Bearer, không bị ảnh hưởng). Test: revoked+key → 401 ở
  manifest + workflows list; key đơn độc / session sống+key → 200;
  persona revoked qua adapter → 401, persona sống → 200.
- **MSEC307×2 (Nhật ký lộ stack trace) — sửa thật.**
  `AuditService.SanitizeDetails` nay scrub stack frame
  (`at Ns.Type.Method() in …cs:line N`), dòng `--- End of … ---`,
  header/tail exception (`System.XException: …`) và đường dẫn mã nguồn,
  áp cả lúc ghi (DurableLogWriter/RecordAsync) lẫn lúc đọc/xuất
  (LogsController GET + export CSV/JSON) nên dòng cũ trong DB cũng được
  che. Chi tiết exception đầy đủ vẫn ở log console phía máy chủ (ECS),
  không vào journal của tenant. Test unit + integration (dòng SystemLogs
  chứa stack có sẵn → journal/export không còn dấu vết stack).
- **MSEC204×2 (billing cancel/cancel-renewal lần hai trả 200) — quyết
  định: giữ idempotent, documented.** Chuẩn API billing: huỷ gia hạn
  retry/double-click không được lỗi hay áp hai lần. Cả hai endpoint nhất
  quán: lần đầu lật `CancelAtPeriodEnd` + ghi 1 audit; lần sau 200 cùng
  trạng thái cuối + `alreadyCancelled=true`, không audit trùng, không
  đổi trạng thái. Không đổi sang 409. Test cả hai endpoint.
- **MSEC201 (quota-blocked 8 request đồng thời → 2 exception trên test
  host SQLite) — sửa thật.** Endpoint `POST
  /api/studio/workflows/quota-blocked` trước đây không qua QuotaGate:
  `CheckAsync` reset/ghi snapshot quota tracker dùng chung và audit
  insert là write — SQLite single-writer nên request song song văng
  "database is locked" 500. Nay serialize check+audit qua `QuotaGate`
  như mọi đường quota khác, và connection SQLite được thêm
  `Default Timeout=30` (busy_timeout) để write đồng thời xếp hàng thay
  vì fail ngay. Trên Postgres (VPS demo live) insert đồng thời không
  khoá nhau kiểu đó (row-level locking), nhưng reset tracker dùng chung
  vẫn cần gate; chi phí không đáng kể cho endpoint hiếm này. Test: 16
  report song song trên tenant Free đầy 5/5 → tất cả 200 blocked, đủ 16
  audit, không 5xx.
- MSEC303×4 (endpoint public rule-depth) giữ nguyên documented model
  mismatch như vòng trước; MSEC103×12/201/204 trong persona run phần
  lớn thuộc lớp SystemLogs false positive — không sửa mù.
- Test thật (VPS, Docker SDK 9 + ASP.NET runtime 8, feed 3.1.0-dev):
  `Wave15EnterpriseFixTests` 7/7; regression Security + durable audit +
  quota/billing/agent 53/53; full backend 315/319 (4 fail là `wwwroot`
  frontend chưa build trong bản copy test — có từ trước). Chưa chạy lại
  licensed Enterprise audit (integrator chạy sau khi lõi xong).

## Vòng integrator chốt xanh (2026-12-22, licensed audit chạy lại thật)

Feed 3.1.0-dev pack lại từ lõi `9d53f86c`
(`core/wave15-oracle-audit-exclude`: Wave15 oracle loại trừ passive
log/audit/telemetry + QA C2 batch listener nhiều bảng + C3 InsideOut
substantive override thắng cả CLR/table; xem `docs/LOCAL-NUGET-FEED.md`),
56 package, manifest `core_sha=9d53f86c…`. Chạy trên VPS Docker SDK 9 +
runtime 8 (không roll-forward net9), license Enterprise qua env-file,
test host in-process cô lập, không đụng live container/DB.

Kết quả licensed audit: từ 337 finding Blocking còn **14 finding, tất cả
documented mismatch, 0 unexpected** — Enterprise persona run xanh
(161 endpoint, 631 persona probe, 559 IAST probe, 38 business-logic
probe, 9 finding documented) và full `MUONROI_SECURITY_FULL=1` xanh
(1122 boundary mutation, 1941 business-logic/simulation probe, 741 flow
chain, Unhandled5xx=0). Phân loại 14 finding còn lại: MSEC101×4
TenantHeaderClaimMismatch (session tenant thắng, header bị bỏ qua),
MSEC102×3 endpoint session-only, MSEC204×2 billing cancel idempotent
(documented ở trên), MSEC303×4 endpoint public rule-depth + 1 Info
webhook thanh toán 503 graceful. Không baseline mù: mỗi lớp có test tay
chứng minh an toàn (`IsDocumentedModelMismatch` + Wave15 tests).

Finding thật phát hiện thêm trong vòng này và đã sửa thật ở demo:
MSEC102×2 (`golden-orders/capture`, `workflows/quota-blocked` khai
`workflows.manage` nhưng không enforce — session 0 quyền ghi được;
nay 403), MSEC307×2 (category logger framework
`Microsoft.AspNetCore.*` lọt vào Nhật ký; nay `SanitizeCategory` +
scrub marker framework trong message, cả lúc ghi lẫn đọc/export), và
QA C1 crafted JWT (`{"iss":123,"scope":"user-session"}`, payload mảng)
làm `PresentedSessionIsDead` ném 500; nay kiểm ValueKind/root Object và
fail-closed 401 kể cả kèm AgentApiKey đúng.

Test: lõi Wave15 59/59, Enterprise 237/237, OSS SecurityTesting
171/171; demo Wave15 9/9, security suite (licensed) 34/34, full backend
321/321 khi có wwwroot frontend build (chạy không license env như CI;
có license env thì 5 test Free-fallback fail đúng kỳ vọng vì license
thật đang bật). Quota concurrency kiểm trên Postgres thật (container
tạm, không đụng DB live): guest Free đầy 5/5 workflow, 16 report
quota-blocked song song → 16/16 HTTP 200 blocked, đủ 16 audit
`quota.blocked`, không 5xx.

## Giới hạn

- Enterprise persona/IAST + full deep-simulation đã chạy licensed thật
  ở vòng integrator trên và xanh (chỉ còn documented mismatch). Chạy
  lại khi đổi bề mặt auth/endpoint: cần license env
  `security.runtime_audit` + `MUONROI_SECURITY_FULL=1` cho full run.
- Revocation store in-memory: restart là mất danh sách jti đã revoke
  (SessionVersion trong DB vẫn chặn token trước logout), và
  multi-instance cần Redis store của Muonroi.Auth.
- Khai báo `AuthorizePermission` là metadata mô tả enforcement thật trong
  action/middleware, không phải policy `[Authorize]`; đổi enforcement mà
  quên sửa bảng khai báo thì MSEC001 không bắt được (MSEC101/manual bắt).
- Boundary runner chạy với ApiKey (trusted caller) để chạm validation;
  mutation biên có thể tạo dữ liệu trong DB test cô lập.
