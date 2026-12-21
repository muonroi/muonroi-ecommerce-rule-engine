# Plan nâng cấp muonroi-ui-engine để adapt tốt với BE (muonroi-building-block)

Ngày lập: 2026-12-21. Bối cảnh: demo Studio (repo muonroi-ecommerce-rule-engine) phải tự chế
canvas/palette/form/lịch sử/log bằng vanilla JS vì ui-engine OSS chưa cung cấp widget dùng được,
contract BE↔FE chưa dùng chung, activation FE tách rời license BE. Plan này rút kinh nghiệm trực
tiếp từ demo đó. Ước lượng effort tính theo dev-tuần cho 1 dev FE + hỗ trợ BE bán thời gian.

## Hiện trạng (đã kiểm chứng trên repo)

- OSS: `@muonroi/ui-engine-core` (manifest/headless runtime, ~1.250 dòng TS: contracts, catalog,
  runtime, validation, http, license), `-react`, `-angular`, `-primeng`, `Muonroi.Ui.Engine.Mvc`.
- Thương mại: `-rule-components` (rule-flow, decision-table, feel, trace-viewer, cep, nrules,
  rule-test), `-rule-components-primeng`, `-signalr`, `-sync`.
- Services trong rule-components gọi fetch tay tới endpoint mặc định cứng
  (`/api/v1/feel/evaluate`...), chưa có typed client dùng chung.
- MVC bridge mỏng, chưa có `AddMuonroiUiEngine()` một dòng (manifest/catalog/activation/SignalR).
- FE activation cần JWT riêng; BE đã verify license nhưng không cấp token cho FE.
- Node catalog/config/validation định nghĩa riêng ở BE, FE và agent manifest → nguy cơ lệch.

## Nguyên tắc

1. Một nguồn sự thật: contract schema sinh từ BE, FE + agent cùng đọc.
2. OSS đủ dùng để lan rộng; thương mại bán nâng cao (realtime cộng tác, AI, governance sâu),
   không bán thứ cơ bản khiến OSS vô dụng.
3. Mọi phase có demo kiểm chứng trên app thật (ecommerce-rule-engine) trước khi coi là xong.
4. Không phá vỡ API hiện có: thêm mới, deprecate dần, semver rõ ràng.

---

## Phase 0 — Contract dùng chung (nền móng) · ~2 tuần

Mục tiêu: BE khai báo node một lần, FE/agent tự hiểu.

- Định nghĩa `Muonroi.Ui.Contract` (JSON Schema + TS types + C# models):
  node type (ports vào/ra, branch kinds Đúng/Sai), config field (type, required, default,
  options, validation, i18n label/description), fact naming, graph schema, error codes.
- BE: `GET /api/ui/contract` sinh từ NodeCatalog hiện có; version hoá (`contractVersion`),
  ETag/cache; test snapshot chống lệch.
- FE core: `loadContract(url)` → palette/form/validation sinh tự động; xoá NODE_DEFS viết tay.
- Agent manifest dùng chung contract (thay phần nodes tự sinh riêng).
- Acceptance: thêm 1 node type mới ở BE → Studio tự hiện palette + form đúng, không sửa FE;
  contract test chạy trong CI cả hai repo.

## Phase 1 — Typed client SDK `@muonroi/ui-engine-client` · ~1,5 tuần

- Typed methods: workflows CRUD/version/publish, simulate/run, runs, logs, license status,
  agent, pdf templates/preview, decision tables, feel evaluate/autocomplete.
- Auth tập trung: ApiKey/AgentApiKey/activation token, tự gắn header, phân biệt rõ 3 loại khoá
  trong API + thông điệp lỗi tiếng Việt/Anh theo locale; 401 → lỗi có mã + hướng dẫn xử lý.
- Resilience: retry khi instance ngủ (502/503 lúc wake), timeout, correlation id tự sinh/gửi,
  huỷ request (AbortSignal) cho preview/search.
- Sinh types từ OpenAPI của BE (build-time) để không lệch; publish npm kèm ví dụ 10 dòng.
- Acceptance: demo Studio thay toàn bộ fetch tay bằng SDK; lỗi khoá hiển thị đúng hướng dẫn.

## Phase 2 — Component OSS cơ bản · ~3–4 tuần

Chuyển phần "đủ dùng" từ rule-components xuống OSS (hoặc viết mới gọn hơn):

- `WorkflowCanvas`: kéo thả node, cổng vào/ra, nhánh Đúng/Sai, pan/zoom/fit, undo, minimap,
  chọn nhiều, auto-layout cơ bản; hiệu năng: transform + rAF, chỉ vẽ lại edge liên quan.
- `NodePalette` (nhóm + tìm kiếm, sinh từ contract), `PropertiesPanel` (form sinh từ schema,
  chip chèn dữ liệu `{{fact}}`), `SentenceSummary` (mô tả workflow bằng câu).
- `RunHistoryPanel` (timeline từng bước), `TraceViewer` cơ bản, `DecisionTableEditor` cơ bản,
  `LogViewer` (lọc mức/tìm kiếm).
- Design token + theme (sáng/tối), icon SVG thống nhất, i18n vi/en, accessibility cơ bản
  (keyboard, aria, focus), responsive.
- React trước; Angular/PrimeNG dùng chung core logic (headless) + lớp vỏ mỏng.
- Thương mại giữ: cộng tác realtime nhiều người, AI builder nâng cao, CEP/NRules designer sâu,
  governance/approval, analytics.
- Acceptance: dựng lại Studio demo chỉ bằng component OSS + SDK, xoá được phần lớn JS tự chế;
  test component (Vitest) + visual regression cho canvas.

## Phase 3 — Activation liền mạch BE → FE · ~1 tuần

- BE: `POST /api/ui/activation-token` — khi license BE hợp lệ, cấp JWT ngắn hạn (15–60 phút,
  scope theo tier/feature, tenant) cho FE; refresh tự động trong client SDK.
- FE: rule-components nhận token từ SDK, không bắt user dán JWT; hết hạn tự xin lại;
  license hết hạn → hạ cấp tính năng mềm (read-only) kèm thông báo rõ.
- Bảo mật: token ký bằng khoá riêng của app (không dùng license key), thu hồi theo tenant,
  audit cấp token qua IMLog.
- Acceptance: BE có license Enterprise → mở Studio là component thương mại tự mở, 0 thao tác dán khoá.

## Phase 4 — Host integration một dòng + Realtime · ~2 tuần

- BE NuGet `Muonroi.Ui.Engine.AspNetCore` (net8+net9): `AddMuonroiUiEngine()` +
  `MapMuonroiUiEngine()` phục vụ contract, catalog, activation token, SignalR hub
  (run step streaming, log tail, presence), static assets tuỳ chọn.
- FE `@muonroi/ui-engine-signalr` bản OSS cơ bản: subscribe run/log; bản thương mại:
  cộng tác sửa đồng thời (OT/CRDT nhẹ), comment, approval realtime.
- Acceptance: app BE mới gắn Studio trong <30 dòng code; chạy workflow thấy từng bước sáng realtime.

## Phase 5 — Hệ sinh thái & chất lượng · liên tục

- Template gallery (workflow mẫu cài 1 bấm), connector catalog (Slack/Gmail/Sheets...) khai báo
  bằng contract để FE tự sinh form.
- Docs site: quickstart 5 phút (BE + FE), cookbook, migration guide; ví dụ React/Angular/vanilla.
- CI: contract test hai chiều, bundle-size budget, a11y check, e2e Playwright trên demo app.
- Versioning: contractVersion độc lập với package version; changelog + chính sách deprecate.

## Rủi ro & lưu ý

- Ranh giới OSS/thương mại: chuyển component xuống OSS cần quyết định kinh doanh; giữ lại
  đủ giá trị thương mại (realtime cộng tác, AI, governance) để không tự phá doanh thu license.
- Bundle size rule-components hiện lớn (~15 MB bản đóng gói): tách lazy-load theo component.
- Contract phải ổn định sớm; thay đổi phá vỡ sau Phase 2 sẽ đắt — đầu tư review schema ở Phase 0.
- SignalR trên hosting free/1 instance ổn; scale-out cần backplane (Redis) — ghi rõ trong docs.

## Thứ tự ưu tiên nếu nguồn lực hạn chế

Phase 0 → 1 → 3 (giá trị adapt BE cao nhất, effort thấp) → 2 (giá trị lan rộng) → 4 → 5.
Sau Phase 0+1+3, demo hiện tại đã bỏ được phần lớn code keo; sau Phase 2 mới thay được canvas tự chế.
