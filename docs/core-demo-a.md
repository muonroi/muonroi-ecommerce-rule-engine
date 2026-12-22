# Nhánh A — cây giải thích DecisionTrace + local NuGet feed (core-demo-a)

Base demo `298c8d2` (P5 integrated), lõi `182ab6fa` (develop merge của
`core/rule-pdf-improvements`). Mọi `PackageReference` Muonroi ở placeholder
nhất quán `3.1.0-dev` (giống nhánh C); feed chính thức do nhánh này dựng —
xem `docs/LOCAL-NUGET-FEED.md`.

## 1. Backend: trace cây từ lõi

- `PricingService` chạy `RuleOrchestrator.ExecuteWithTraceAsync(BestEffort)`
  thay cho `ExecuteWithResultAsync`: cùng một lượt chạy, cộng cây
  `DecisionTrace` của lõi (mỗi rule áp/không áp/bỏ qua/không đạt, lý do,
  giá trị fact trước/sau, bảng quyết định lồng dưới rule của nó).
- `DecisionTablePricingRule` và node bảng quyết định trong simulate dùng
  `IDecisionTableExecutor.ExecuteWithTraceAsync`; cây của bảng (từng dòng
  + từng điều kiện) lồng vào node rule qua `DecisionTraceScope` của lõi.
- Rule demo trả `RuleResult.Applied/NotApplied` kèm lý do tiếng Việt thay
  vì `Passed()` trơn: hạng Thường, thân thiết/mùa vụ/đơn đầu 0%, coupon
  trống/bị từ chối, khuyến mãi tự động không khớp đều hiện **Không áp
  dụng** kèm lý do, không còn bị lõi suy thành "Đã áp dụng".
- Contract trả về: `PricingResponse.decisionTrace` và
  `SimulateWorkflowResponse.decisionTrace` (cùng cây với
  `result.decisionTrace`). Simulate ghép hai nhóm: "Tính giá gốc bằng lõi
  Muonroi" (cây lõi) + "Các bước bạn cấu hình trong quy trình" (từng node
  canvas, outcome do simulation quyết định nơi có ngữ cảnh đủ điều kiện,
  node bảng quyết định mang cây bảng làm con).
- `Services/DecisionTraceView.cs` map cây lõi sang contract trình bày:
  tên rule/bảng/điều kiện tiếng Việt, nhãn outcome/kind tiếng Việt, lý do
  tiếng Anh của lõi (dòng bảng quyết định, điều kiện FEEL, hit policy)
  dịch sang tiếng Việt, thay đổi giá trị định dạng tiền/%/hạng/quyết định
  ("Tạm tính: chưa có → 600.000đ"), và làm giàu node rule bằng dòng
  breakdown đối chiếu tiền. Giá trị thô + metadata giữ trong JSON để UI
  chỉ hiện ở mục Nâng cao.
- Adapter fallback `FromLegacy`: nếu package không có DecisionTrace
  (chưa dựng feed), cây được dựng từ `RuleTraceEntry` phẳng + breakdown
  theo cùng contract, `sourceLabel` ghi rõ là adapter chờ feed. Với feed
  3.1.0-dev hiện tại, đường lõi luôn chạy.

## 2. Frontend: cây giải thích đọc được

- `frontend/src/decision-trace.js` render cây dưới "Vì sao ra số này?"
  trong panel chạy thử tính giá: badge Đã áp dụng / Không áp dụng /
  Không chạy / Không đạt kèm icon SVG (không emoji), lý do tiếng Việt,
  danh sách trước → sau; nhóm và tầng trên mở sẵn, dòng/điều kiện của
  bảng quyết định thu gọn trong `<details>`. JSON thô chỉ ở
  "Nâng cao: dữ liệu JSON của cây giải thích".
- CSS `.dt-*` trong `studio.css`, có biến thể dark mode.

## 3. Feed + version

- `scripts/build-local-feed.sh` + `scripts/local-feed-closure.py`: đóng
  gói closure 57 package từ lõi `182ab6fa` (worktree tạm, không sửa cây
  lõi) vào `local-feed/` (gitignore nupkg), ghi `feed-manifest.txt`, xoá
  cache NuGet cùng version để restore nhận bản mới.
- `nuget.config` ở gốc repo: package source mapping `Muonroi.*` chỉ từ
  `./local-feed`, còn lại nuget.org.
- Dockerfile copy `nuget.config` + `local-feed/` trước restore và báo lỗi
  rõ nếu feed rỗng (chạy script trước `docker build`).

## Kiểm chứng

Xem báo cáo nhánh: build feed thật, restore/build/test, chạy API thật và
smoke `POST /api/pricing/quote` + `POST /api/studio/workflows/simulate`
kiểm tra cây (node không áp dụng + lý do, bảng quyết định lồng con,
trước/sau), frontend check.
