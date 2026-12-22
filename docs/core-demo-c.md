# Nhánh C — demo dùng lõi rule mới (core-demo-c)

Base demo `298c8d2` (P5 integrated), core `56d2657e`. Mọi
`PackageReference` Muonroi giữ nguyên dạng package, version placeholder
nhất quán `3.1.0-dev` — local NuGet feed / version chốt do nhánh A lo.
Không có `nuget.config` trong nhánh này.

## 1. Collect cộng dồn + idempotency + limits

- Hit policy đầy đủ do core chạy: `HitPolicyExecutor` chỉ còn dịch lỗi
  Unique/Any sang tiếng Việt + nhãn tiếng Việt; workaround cộng tay
  Collect*/OutputOrder đã xoá, decorator executor đã bỏ khỏi DI.
  `aggregatedByDemo` luôn `false` (giữ tương thích API),
  `aggregatedByCore` báo core đã aggregate.
- Khuyến mãi tự động cộng dồn qua bảng quyết định `CollectSum` của core
  (`AutoPromotionService.EvaluateCollectAsync`): mỗi khuyến mãi đang bật
  là một dòng (ngưỡng + hạng → số tiền giảm), tổng lấy từ output đã
  aggregate và đối chiếu với từng khoản trong breakdown. Áp dụng ở tính
  giá thật, tạo/sửa đơn trong Dữ liệu và import Excel/CSV.
- Idempotency key chống chạy trùng (`IRuleIdempotencyStore` của core,
  header `Idempotency-Key`, response replay kèm
  `Idempotency-Replayed: true`; lỗi 4xx không lưu để retry được):
  - `POST /api/studio/promotion-wizard/save` — xuất bản không tạo hai
    phiên bản khuyến mãi/workflow.
  - `POST /api/dynamic/{entity}` — tạo đơn không áp khuyến mãi hai lần,
    không chạy data-trigger hai lần.
  Frontend sinh khoá theo nội dung + lượt; lưu/tạo thành công thì đổi
  lượt nên thao tác chủ đích tiếp theo vẫn chạy. Store mặc định
  in-memory (một process); nhiều instance cần đăng ký store chia sẻ
  (DB/Redis) sau cùng interface.
- Limits mặc định của core cấu hình tường minh:
  `RuleExecutionLimits.Default` cho orchestrator
  (`MRuleEngineOptions.ExecutionLimits`), decision-table engine
  (`DecisionTableEngineOptions.ExecutionLimits`) và từng lần tính giá
  (`RuleExecutionRequest.Limits`).

## 2. Golden-set bộ đơn mẫu

`GoldenSet`/`GoldenSetRunner` từ `Muonroi.RuleEngine.Testing` (package
được thêm vào Api project). Baseline lưu theo tenant trong bảng
`GoldenBaselines` (JSON của core, version tăng mỗi lần lưu mốc).

- `GET /api/studio/golden-orders?tenantId=…` — trạng thái mốc + danh
  sách đơn mẫu.
- `POST /api/studio/golden-orders/capture` — lưu mốc hiện tại (audit
  `golden.capture`).
- `POST /api/studio/golden-orders/run` — chạy lại 5 đơn mẫu qua pricing
  thật, báo case `passed`/`changed`/`error` kèm từng dòng lệch tiền
  tiếng Việt (mốc → mới, delta = mới − mốc).

UI tối thiểu nằm trong wizard Tạo khuyến mãi: panel “Bộ đơn mẫu” với
nút Lưu mốc hiện tại / Chạy lại bộ đơn mẫu và danh sách case đổi.

## Kiểm chứng cục bộ (trước khi nhánh A chốt feed)

Pack closure package từ core `56d2657e` vào feed tạm ngoài repo với
version `3.1.0-dev`, build demo + tests xanh, chạy API thật và smoke
qua HTTP: golden capture → run xanh 5/5 → xuất bản khuyến mãi (gửi lại
cùng key bị replay, một version) → tạo đơn 600.000đ giảm 60.000đ (gửi
lại cùng key bị replay, một đơn) → golden run báo 3 case đổi kèm delta
tiền → bảng `promotion-stacking` CollectSum ra 0.15,
`aggregatedByCore=true`.
