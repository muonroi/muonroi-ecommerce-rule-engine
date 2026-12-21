# Bộ test case theo role — Muonroi demo (chuẩn ISTQB)

> **Phiên bản bộ test:** 2.6 — chuẩn hoá theo cấu trúc tester chuyên nghiệp (ISTQB):
> mỗi test case có ID, role/persona, module, loại test, priority + severity,
> tiền điều kiện, dữ liệu test cụ thể, bước đánh số, kết quả kỳ vọng theo từng bước,
> tiêu chí PASS/FAIL đo được, hậu điều kiện/dọn dữ liệu và truy vết yêu cầu/feedback.
> **Phạm vi:** demo https://demo.muonroi.com — 80 case (49 case gốc: SHOP/TECH/BUY 12, OPS 13; regression P2: SHOP-13, OPS-14, TECH-13, PRICE-01..05, SYNC-01..10; regression P3-A: TRUST-01..08; regression P3-B: PROMO-01..05).
> **Mục đích:** chấm điểm công bằng giữa các vòng "blind" (người test không biết kết quả
> vòng trước, không được gợi ý) và làm cổng chất lượng (blocker gate) trước khi mời
> người dùng thật/khách hàng tiềm năng vào demo.

---

## 1. Định nghĩa thuật ngữ

| Thuật ngữ | Định nghĩa dùng trong tài liệu này |
|---|---|
| **Test case** | Đơn vị kiểm thử nhỏ nhất: một mục tiêu kiểm chứng, có tiền điều kiện, dữ liệu, bước, kết quả kỳ vọng và tiêu chí PASS/FAIL đo được. |
| **Kịch bản role (test scenario / user journey)** | Chuỗi test case chạy theo thứ tự hành trình người dùng thật của một role, có phụ thuộc dữ liệu giữa các case và điểm dừng (stop point). |
| **Persona / Role** | Nhóm người dùng đại diện: SHOP (chủ shop không biết code), TECH (khó tính/kỹ thuật), OPS (vận hành SME), BUY (chủ doanh nghiệp cân nhắc mua). |
| **Blind test** | Người test chỉ nhận persona + mục tiêu, không xem kết quả vòng trước, không được gợi ý thao tác. Bước chi tiết trong tài liệu là kịch bản cho người quan sát đối chiếu. |
| **Severity** | Mức nghiêm trọng của lỗi nếu case FAIL: `blocker` = role không dùng/không mua được; `major` = dùng được nhưng đau/mất niềm tin rõ; `minor` = khó chịu nhỏ. Severity quyết định trọng số điểm. |
| **Priority** | Thứ tự chạy/sửa: `P0` Critical, `P1` High, `P2` Medium/Low. Priority ≠ severity: một lỗi minor ở trang giá vẫn có thể P1 vì ảnh hưởng niềm tin mua hàng — khi lệch nhau, ghi rõ trong báo cáo lỗi. |
| **Loại test** | `functional` (chức năng đúng), `usability` (dễ hiểu/dễ dùng/niềm tin), `security` (bảo mật/phân quyền/cách ly), `negative` (đầu vào/điều hướng sai phải xử lý sạch), `boundary` (giá trị biên/ngưỡng/quota). |
| **Tiền điều kiện (precondition)** | Trạng thái hệ thống/dữ liệu/tài khoản phải đúng trước bước 1. Không đạt tiền điều kiện = case **Blocked**, không tính PASS/FAIL, phải ghi lý do. |
| **Hậu điều kiện (postcondition)** | Trạng thái để lại sau case + việc dọn dữ liệu, để case sau trong chuỗi chạy đúng và không ô nhiễm dữ liệu dùng chung. |
| **PASS / FAIL / Blocked / N/A** | PASS = đạt *toàn bộ* tiêu chí đo được. FAIL = thiếu ≥1 ý (kể cả "chưa có tính năng"). Blocked = không chạy được vì tiền điều kiện/môi trường. N/A chỉ dùng khi case bị loại chính thức khỏi phiên bản bộ test (ghi lý do + phiên bản). |
| **Blocker gate (cổng chặn)** | Bất kỳ case severity `blocker` nào FAIL thì role đó **không đạt**, bất kể điểm số. Xem mục 5. |
| **Truy vết (traceability)** | Liên kết case ↔ yêu cầu (REQ-*) ↔ feedback gốc (FB-BLIND-R1/R2 + P0/P1). Xem ma trận mục 6. |
| **Tenant** | Một doanh nghiệp/khách hàng trên hệ thống đa khách hàng; dữ liệu tenant này phải cách ly khỏi tenant khác. |
| **Quota** | Giới hạn theo gói: số workflow, lượt chạy, người dùng, kết nối. |
| **Secret** | Khoá kết nối/webhook secret; chỉ hiển thị đầy đủ lúc tạo hoặc qua thao tác hiện có kiểm soát quyền. |
| **Regression / Retest** | Retest = chạy lại case FAIL sau khi sửa. Regression = chạy lại các case liên quan để chắc chắn sửa không làm hỏng chỗ khác. |

## 2. Môi trường, dữ liệu và quy ước thực thi

- **Môi trường chuẩn mỗi vòng:** tài khoản demo seed mới hoặc phiên khách dùng thử mới,
  dữ liệu mẫu gốc, trình duyệt sạch (không cache phiên cũ), desktop 1440px trừ khi case
  ghi khác (OPS-10: 1366px). Ghi: phiên bản/build demo, thời gian bắt đầu–kết thúc,
  trình duyệt, thiết bị.
- **Giới hạn thời gian:** mặc định 10 phút/case; case ghi thời gian riêng thì theo case
  (vd SHOP-01: 30 giây; SHOP-03: 3 phút). Vượt giới hạn mà chưa xong = FAIL (ghi thời gian thực).
- **Người quan sát chỉ ghi:** PASS/FAIL theo tiêu chí, thời gian, số lần kẹt >30 giây,
  trích nguyên văn chỗ người test phàn nàn, lỗi console/network nếu có. Không giải thích
  thay hệ thống, không gợi ý. Với SHOP/OPS không dùng thuật ngữ kỹ thuật khi hướng dẫn;
  nếu người test phải hỏi "cái này nghĩa là gì" với một nhãn trên màn hình, ghi vào case tương ứng.
- **Bằng chứng (evidence):** mỗi FAIL phải có ít nhất một bằng chứng: ảnh chụp màn hình,
  file xuất/PDF, mã trạng thái HTTP, hoặc trích nguyên văn thông báo. Không ghi mật khẩu,
  token, secret plaintext vào báo cáo — chỉ ghi 4 ký tự cuối/claim không nhạy cảm.
- **Dữ liệu test:** dùng đúng số liệu ghi trong từng case (vd đơn 600.000đ, biên
  500.000đ/499.999đ, CSV 20 dòng lỗi dòng 7, CSV 100 dòng 95 đúng/5 lỗi). Đổi dữ liệu
  giữa các vòng làm mất tính so sánh blind — nếu buộc đổi, ghi vào báo cáo và tăng phiên bản bộ test.
- **Entry criteria (điều kiện bắt đầu vòng):** demo truy cập được, /health OK, seed dữ liệu
  gốc đã reset, tài khoản/phiên dùng thử mới sẵn sàng, bộ case đúng phiên bản đã chốt.
- **Exit criteria (điều kiện kết thúc vòng):** 49/49 case có kết quả PASS/FAIL/Blocked kèm
  bằng chứng; mọi FAIL blocker/major đã có báo cáo lỗi; điểm role + cổng blocker đã tính;
  dữ liệu test đã dọn theo hậu điều kiện từng case.

## 3. Persona của 4 role

| Role | Persona | Mục tiêu của họ | Điều làm họ bỏ đi |
|---|---|---|---|
| **SHOP** | Chủ shop thời trang, quen Shopee/TikTok Shop + Excel, chưa từng dùng API/webhook | Tự tạo khuyến mãi, in hoá đơn, biết đơn nào được giảm | Thuật ngữ kỹ thuật/JSON thô, giá không rõ, phải nhờ kỹ thuật |
| **TECH** | Dev/lead kỹ thuật, soi bảo mật, biên số, lỗi hệ thống; không tin demo đẹp | Tìm chỗ lộ dữ liệu, tính sai, sập khi bị phá | Rò tenant/secret, token cấp ẩn danh, SSRF, stack trace |
| **OPS** | Nhân viên vận hành/quản lý sàn, giỏi quy trình, ngại API/webhook/secret | Nối hệ thống bán hàng, theo dõi chạy, xử lý lỗi hằng ngày | Lỗi âm thầm, không lọc/chạy lại được, lệch múi giờ, quota bất ngờ |
| **BUY** | Chủ SME quyết định chi tiền; quan tâm tổng chi phí, rủi ro dữ liệu, hỗ trợ, đường thoát | Đủ thông tin để ký/mua mà không tin lời hứa miệng | Giá mập mờ, khoá dữ liệu, không audit, hỗ trợ không cam kết |

## 4. Kịch bản role — chuỗi case theo hành trình người dùng

Chạy đúng thứ tự trong chuỗi: case sau dùng dữ liệu/trạng thái case trước để lại
(xem hậu điều kiện từng case). **Điểm dừng (stop point):** khi gặp điều kiện dừng,
ngừng chuỗi của role đó, ghi Blocked cho các case còn lại phụ thuộc, chuyển sang role
khác; không cố chạy tiếp trên trạng thái đã hỏng vì kết quả sẽ không còn ý nghĩa blind.

### 4.1 SHOP — Từ thấy quảng cáo đến gửi file cho kế toán

| Thứ tự | Case | Hành trình | Phụ thuộc |
|---:|---|---|---|
| 1 | SHOP-01 | Thấy landing, hiểu sản phẩm | — |
| 2 | SHOP-02 | Xem giá, chọn gói | — |
| 3 | SHOP-03 | Vào dùng thử | — |
| 4 | SHOP-04 | Tạo giảm 10% ≥500.000đ | Workspace SHOP-03 |
| 5 | SHOP-05 | Giảm cố định + định dạng VND | Workflow SHOP-04 |
| 6 | SHOP-06 | Biên 500.000/499.999/0đ | Workflow SHOP-04 (đã khôi phục) |
| 7 | SHOP-07 | Xuất PDF hoá đơn | Kết quả SHOP-04 |
| 8 | SHOP-08 | Thông báo khi đủ điều kiện | Workflow đang bật |
| 9 | SHOP-09 | Xem lịch sử giảm giá | Lần chạy SHOP-06 |
| 10 | SHOP-10 | Nhập CSV sản phẩm | Workspace |
| 11 | SHOP-11 | Xuất file cho kế toán | SHOP-09/10 |
| 12 | SHOP-12 | Tìm hỗ trợ khi kẹt | Bất kỳ màn hình nào |

**Điểm dừng SHOP:** SHOP-03 FAIL (không vào được workspace) → dừng, SHOP-04→11 Blocked,
chỉ chạy SHOP-12. SHOP-04 FAIL → SHOP-05/06/08/09 Blocked (trừ khi dùng workflow mẫu
tương đương và ghi rõ trong báo cáo là đã thay tiền điều kiện).

### 4.2 TECH — Phá hệ thống theo thứ tự rủi ro giảm dần

| Thứ tự | Case | Hành trình | Phụ thuộc |
|---:|---|---|---|
| 1 | TECH-01 | Cách ly tenant | 2 tenant A/B |
| 2 | TECH-02 | Activation token ẩn danh | Endpoint token |
| 3 | TECH-03 | Secret plaintext | Quyền cấu hình kết nối |
| 4 | TECH-04 | SSRF HTTP node | Workflow HTTP |
| 5 | TECH-05 | Leo quyền admin | User thường |
| 6 | TECH-06 | Biên số tiền | Workflow giảm giá |
| 7 | TECH-07 | Route lỗi/stack trace | Đã đăng nhập |
| 8 | TECH-08 | Webhook sai secret/replay | Webhook OPS-02 hoặc tự tạo |
| 9 | TECH-09 | Focus/Esc giữ trạng thái | Workflow ≥5 node |
| 10 | TECH-10 | XSS + formula injection | Nhập/xuất CSV |
| 11 | TECH-11 | Vượt quota | Tenant gói thấp/seed sát ngưỡng |
| 12 | TECH-12 | Đăng xuất/token cũ | Phiên đăng nhập |

**Điểm dừng TECH:** phát hiện rò dữ liệu thật của tenant khác hoặc secret production →
**dừng toàn bộ vòng test ngay**, báo cáo khẩn, không khai thác tiếp. TECH-01/02/03/04/05
là P0: FAIL bất kỳ case nào vẫn chạy tiếp các case độc lập để đủ dữ liệu chấm điểm,
nhưng cổng blocker của TECH coi như không đạt (mục 5).

### 4.3 OPS — Vận hành một ngày làm việc

| Thứ tự | Case | Hành trình | Phụ thuộc |
|---:|---|---|---|
| 1 | OPS-01 | Kết nối khoá dịch vụ ngoài | Khoá test |
| 2 | OPS-02 | Nhận đơn webhook, map trường | Workflow webhook |
| 3 | OPS-03 | Cảnh báo khi chạy lỗi | Kết nối OPS-01 |
| 4 | OPS-04 | Lọc lịch sử lỗi hôm nay | Lịch sử ≥10 lần chạy |
| 5 | OPS-05 | Chạy lại lần lỗi | Lần lỗi OPS-03/04 |
| 6 | OPS-06 | Nhập bảng giá 100 dòng | CSV chuẩn bị sẵn |
| 7 | OPS-07 | Lịch 08:00 giờ VN | Workflow trigger lịch |
| 8 | OPS-08 | Mức dùng quota | Tenant đã dùng quota |
| 9 | OPS-09 | Quyền nhân viên chỉ xem | Admin tenant |
| 10 | OPS-10 | Focus workflow dài | Workflow ≥10 node, 1366px |
| 11 | OPS-11 | Link workflow đã xoá | URL cũ |
| 12 | OPS-12 | PDF nhiều trang đối chiếu | Dữ liệu nhiều dòng |
| 13 | OPS-13 | Zalo tự gia hạn token, Telegram trong dropdown, một nơi lưu khoá | Khoá Zalo test + workflow thông báo |

**Điểm dừng OPS:** OPS-01 FAIL → OPS-03 Blocked (không có kênh cảnh báo). OPS-02 FAIL →
ghi rõ panel webhook thiếu gì; OPS-05 chỉ chạy nếu có sẵn lần chạy lỗi từ seed.

### 4.4 BUY — Thẩm định trước khi ký

| Thứ tự | Case | Hành trình | Phụ thuộc |
|---:|---|---|---|
| 1 | BUY-01 | Tổng chi phí thật | Trang giá |
| 2 | BUY-02 | Dùng thử → trả phí giữ dữ liệu | Workspace dùng thử có dữ liệu |
| 3 | BUY-03 | Điều khoản dữ liệu/đường thoát | Trang điều khoản |
| 4 | BUY-04 | Bằng chứng cách ly tenant | Tài liệu bảo mật + demo |
| 5 | BUY-05 | Audit log | Admin + thao tác mẫu |
| 6 | BUY-06 | Quota/đổi gói/hoàn tiền | Trang giá + trang gói |
| 7 | BUY-07 | Hỗ trợ/SLA | Trang hỗ trợ |
| 8 | BUY-08 | Nhập hệ cũ, xuất toàn bộ | CSV mẫu + workspace |
| 9 | BUY-09 | PDF chứng từ kế toán VN | Mẫu hoá đơn |
| 10 | BUY-10 | Thu hồi secret | Kết nối + user nhân viên |
| 11 | BUY-11 | Webhook retry/lịch sử giao | Endpoint test tắt/bật được |
| 12 | BUY-12 | Chất lượng bề mặt công khai | 5 trang công khai |

**Điểm dừng BUY:** BUY-01/02/03/04 là blocker niềm tin: FAIL bất kỳ case nào thì kết luận
"chưa sẵn sàng bán cho role này" bất kể các case sau PASS; vẫn chạy hết chuỗi để có đủ
danh sách việc phải sửa.

## 5. Quy tắc chấm điểm và cổng blocker

### 5.1 Trọng số theo severity

| Severity | Trọng số (điểm khi PASS) | Điểm khi FAIL |
|---|---:|---:|
| blocker | 5 | 0 |
| major | 3 | 0 |
| minor | 1 | 0 |

- **Điểm role** = (tổng điểm đạt / tổng điểm tối đa của role) × 100, làm tròn 1 chữ số thập phân.
- **Điểm tổng** = trung bình cộng điểm 4 role (mỗi role ngang nhau, không để role nhiều
  case lấn át; OPS có 13 case từ phiên bản 2.1, điểm role vẫn quy về /100).
- **Blocked:** không cộng điểm, không tính vào mẫu số của vòng đó, nhưng phải báo cáo riêng
  số case Blocked + lý do; vòng có >2 case Blocked/role thì điểm role đó chỉ là tạm tính.
- **Chỉ số phụ (không cộng điểm):** thời gian trung vị/case, tổng số lần kẹt >30 giây,
  số FAIL do "chưa có tính năng" tách khỏi FAIL do "có nhưng hỏng/khó dùng".

### 5.2 Cổng blocker (blocker gate)

- Bất kỳ case severity `blocker` nào FAIL → role đó **KHÔNG ĐẠT cổng**, ghi cờ đỏ riêng
  trong báo cáo, bất kể điểm số (kể cả ≥90).
- Vòng test chỉ được kết luận "sẵn sàng cho người dùng thật" khi **cả 4 role đều qua cổng
  blocker**. Còn blocker FAIL ở role nào thì việc sửa blocker đó là P0 trước vòng blind sau.
- Retest blocker FAIL: chạy lại đúng case đó + regression các case cùng module (xem ma trận
  truy vết) trên build mới; chỉ gỡ cờ đỏ khi retest PASS kèm bằng chứng.

### 5.3 Ngưỡng diễn giải điểm role

| Điểm role | Diễn giải |
|---|---|
| ≥ 90 và 0 blocker FAIL | Role này dùng/mua được, chỉ còn tinh chỉnh |
| 75–89 hoặc 1 blocker FAIL | Dùng được có điều kiện; blocker là việc phải sửa trước vòng sau |
| 50–74 | Trải nghiệm chưa đạt; sửa major/blocker theo thứ tự điểm mất |
| < 50 | Chưa sẵn sàng cho role này |

So sánh giữa các vòng chỉ hợp lệ khi cùng bộ case, cùng trọng số, cùng điều kiện đầu.
Nếu thêm/bớt case, ghi rõ phiên bản bộ test và tính lại điểm vòng trước trên tập case chung.

## 6. Ma trận truy vết yêu cầu / feedback gốc

> Mã `FB-BLIND-R1/R2` phân loại theo **chủ đề feedback** của vòng blind 1 (khám phá lần đầu:
> hiểu sản phẩm, giá, nhãn khó hiểu, JSON thô, bề mặt) và vòng blind 2 (đào sâu: bảo mật,
> biên, quota, vận hành, niềm tin mua hàng); `P0/P1/P2` là ưu tiên sửa suy ra từ severity.
> File gốc không ghi mã phiên blind theo từng case — khi có biên bản vòng blind gốc, gắn mã
> phiên/người test vào cột bằng chứng của báo cáo kết quả để truy vết tới nguồn cụ thể,
> không sửa ID case.

| REQ-ID | Yêu cầu / chủ đề feedback | Case truy vết | Feedback gốc | Ưu tiên |
|---|---|---|---|---|
| REQ-ONB-01/02 | Hiểu sản phẩm, vào dùng thử không thẻ | SHOP-01, SHOP-03 | Blind R1 | P0 |
| REQ-PRICING-01/TCO | Giá VND minh bạch, tổng chi phí thật | SHOP-02, BUY-01, BUY-06 | Blind R1/R2 | P0/P1 |
| REQ-WF-01/02/03 | Tạo khuyến mãi không code, nhãn tiếng Việt, biên ngưỡng | SHOP-04, SHOP-05, SHOP-06, TECH-06, PROMO-01, PROMO-03 | Blind R1/R2 | P0/P1 |
| REQ-PROMO-WIZARD | Wizard khuyến mãi: chạy thử 600.000đ/400.000đ, cảnh báo giảm chồng từng khoản, coupon tuỳ chọn opt-in, lưu quy trình 3 bước dùng được | PROMO-01..04 | P3 nhánh B | P0 |
| REQ-SEED-CLEAN | Seed guest/demo sạch: một shop thời trang, không QA/XSS của phiên khác, công cụ test chỉ trong Nâng cao | PROMO-05 | P3 nhánh B | P1 |
| REQ-PDF-01/MULTI/INVOICE | PDF tiếng Việt, nhiều trang, chứng từ kế toán | SHOP-07, OPS-12, BUY-09 | Blind R1/R2 | P0/P1 |
| REQ-NOTIFY-01 / REQ-OPS-ALERT | Thông báo đủ điều kiện, cảnh báo lỗi | SHOP-08, OPS-03 | Blind R2 | P1 |
| REQ-HISTORY-01/FILTER | Lịch sử tên–giá trị, lọc trạng thái/thời gian | SHOP-09, OPS-04 | Blind R1/R2 | P1 |
| REQ-IMPORT/EXPORT | Nhập CSV/Excel lỗi từng dòng, xuất cho kế toán, xuất toàn bộ | SHOP-10, SHOP-11, OPS-06, BUY-08 | Blind R2 | P1 |
| REQ-PDF-TITLE/PREVIEW | Tiêu đề PDF dài không cắt cụt im lặng (đếm/cảnh báo ký tự), preview trong khung nhìn | SHOP-13 | Blind R3 | P2 |
| REQ-PRICE-COUPON-OPTIN | Coupon opt-in: trống là không áp, nhập mới áp và gắn nhãn rõ | PRICE-01, PRICE-02 | Blind R3 | P2 |
| REQ-PRICE-EXPLAIN | "Vì sao ra số này?" đủ mọi dòng tiền, giảm chồng nhau cộng khớp, quy tắc không áp kèm lý do | PRICE-03, PRICE-04 | Blind R3 | P2 |
| REQ-PRICE-TAX-REVIEW | Thuế 8% (cơ sở tính) và duyệt tay ≥ ngưỡng được giải thích trong kết quả | PRICE-04, PRICE-05 | Blind R3 | P2 |
| REQ-IMPORT-ORDERS | Nhập đơn hàng Excel/CSV: mẫu tải xuống, lỗi từng dòng, dedupe mã đơn, giới hạn 2MB/1.000 dòng, cách ly tenant, chống formula injection | OPS-14, TECH-13 | Blind R3 | P2 |
| REQ-SUPPORT-01/SLA | Tìm hỗ trợ, kênh/giờ/cam kết phản hồi | SHOP-12, BUY-07 | Blind R1/R2 | P1 |
| REQ-SEC-TENANT | Cách ly tenant + bằng chứng niềm tin | TECH-01, BUY-04 | Blind R2 | P0 |
| REQ-SEC-ACTIVATION | Không cấp activation token ẩn danh | TECH-02 | Blind R2 (P0 đã sửa, cần regression) | P0 |
| REQ-SEC-SECRET | Secret che/hiện có kiểm soát, thu hồi | TECH-03, BUY-10, OPS-01 | Blind R2 | P0/P1 |
| REQ-SEC-SSRF | HTTP node chặn địa chỉ nội bộ | TECH-04 | Blind R2 | P0 |
| REQ-SEC-RBAC / REQ-RBAC-UX | Chặn leo quyền API, quyền chỉ xem | TECH-05, OPS-09 | Blind R2 | P0/P1 |
| REQ-ERR-404 / REQ-SURFACE-QUALITY | Route lỗi sạch, bề mặt không link hỏng/chính tả | TECH-07, OPS-11, BUY-12 | Blind R1/R2 | P1/P2 |
| REQ-SEC-WEBHOOK / REQ-WEBHOOK-UX | Webhook secret/replay, panel đủ vòng đời, map trường không code | TECH-08, OPS-02 | Blind R1/R2 | P0/P1 |
| REQ-EDITOR-FOCUS | Focus/fullscreen giữ trạng thái | TECH-09, OPS-10 | Blind R2 | P2 |
| REQ-SEC-XSS | XSS + formula injection | TECH-10 | Blind R2 | P1 |
| REQ-QUOTA-01/UX | Quota chặn đúng ngưỡng, mức dùng minh bạch | TECH-11, OPS-08, BUY-06 | Blind R2 | P1 |
| REQ-SEC-SESSION | Đăng xuất vô hiệu phiên cũ | TECH-12 | Blind R2 | P1 |
| REQ-CONNECT-01 | Kết nối khoá dịch vụ theo hướng dẫn (Gmail app password từng bước có link) | OPS-01 | Blind R1/R2/R3 | P0 |
| REQ-CONNECT-02 | Zalo refresh token + tự gia hạn access token; Telegram trong dropdown kênh; một nơi lưu khoá duy nhất | OPS-13 | Blind R3 | P2 |
| REQ-WEBHOOK-PASTE | Hướng dẫn dán webhook URL vào hệ bán hàng khác (ai dán, dán ở đâu, Haravan/Sapo/Shopee trung thực) | OPS-02 | Blind R3 | P2 |
| REQ-OPS-RETRY | Chạy lại lần lỗi bằng dữ liệu gốc | OPS-05 | Blind R2 | P1 |
| REQ-SCHEDULE-TZ | Lịch chạy giờ Việt Nam, không gõ cron | OPS-07 | Blind R2 | P1 |
| REQ-TRIAL-CONVERT | Dùng thử → trả phí không mất dữ liệu | BUY-02 | Blind R2 | P0 |
| REQ-LEGAL-DATA | Sở hữu/xuất/xoá dữ liệu khi rời đi | BUY-03 | Blind R2 | P0 |
| REQ-AUDIT-01 | Audit log người–thời gian–hành động | BUY-05 | Blind R2 | P1 |
| REQ-WEBHOOK-RELIABILITY | Retry/lịch sử giao, không mất sự kiện âm thầm | BUY-11 | Blind R2 | P1 |

**Độ phủ (coverage) của bộ 49 case:** chức năng lõi (tạo/chạy khuyến mãi, PDF, webhook,
nhập/xuất, lịch, retry), usability/niềm tin (landing, giá, hỗ trợ, điều khoản, bề mặt),
bảo mật (tenant, token, secret, SSRF, RBAC, XSS, session, audit), biên (ngưỡng tiền,
số tiền cực trị, quota, nhập hàng loạt lỗi từng dòng), negative (route lỗi, link đã xoá,
sai secret). Mỗi module quan trọng có ít nhất một case ở role dùng thật và một case soi
bởi TECH/BUY (vd secret: OPS-01 dùng, TECH-03 soi, BUY-10 quản trị).

## 7. Test case chi tiết (49 case gốc + 8 case regression P2; thêm 10 case SYNC ở §10)

### 7.1 Role SHOP — Chủ shop thời trang, không biết code — 12 case, tối đa 44 điểm

#### SHOP-01 — Hiểu sản phẩm trong 30 giây từ landing

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-01 |
| **Tiêu đề** | Hiểu sản phẩm trong 30 giây từ landing |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Landing / Onboarding |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-ONB-01 · FB-BLIND-R1 (hiểu sản phẩm) · P0 |

- **Tiền điều kiện:** Chưa đăng nhập; trình duyệt sạch; mở trang chủ lần đầu; bấm giờ sẵn sàng.
- **Dữ liệu test cụ thể:** Không cần dữ liệu nhập. Persona chỉ được xem màn hình đầu tiên, không cuộn trong 30 giây đầu.
- **Bước thực hiện:**
1. Mở trang chủ, đọc màn hình đầu tiên trong 30 giây, không cuộn.
2. Tự nói lại: sản phẩm làm gì, cho ai, bước tiếp theo là gì.
3. Chỉ vào nút bắt đầu dùng thử/đăng nhập.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Trang tải xong, thông điệp chính + nút bắt đầu nằm trong màn hình đầu tiên.
2. Nói đúng ≥2/3 ý: tạo khuyến mãi/tự động hoá bán hàng không cần code; dành cho shop/doanh nghiệp bán hàng; có bước bắt đầu rõ ràng.
3. Chỉ đúng nút bắt đầu trong ≤5 giây sau khi nói xong.
- **Tiêu chí PASS/FAIL (đo được):** PASS: đúng ≥2/3 ý trong 30 giây VÀ chỉ đúng nút bắt đầu. FAIL: phải cuộn mới hiểu, hiểu sai thành kế toán/kho, hoặc không thấy nút bắt đầu. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không tạo dữ liệu. Ghi nguyên văn câu người test nói lại vào báo cáo.

#### SHOP-02 — Xem giá và chọn gói không cần liên hệ sales

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-02 |
| **Tiêu đề** | Xem giá và chọn gói không cần liên hệ sales |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Pricing / Gói dịch vụ |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-PRICING-01 · FB-BLIND-R1 (giá minh bạch) · P0 |

- **Tiền điều kiện:** Chưa đăng nhập; đang ở trang chủ.
- **Dữ liệu test cụ thể:** Nhu cầu mẫu: shop nhỏ, ~500 đơn/tháng, 2 người dùng.
- **Bước thực hiện:**
1. Tìm mục giá/gói từ trang chủ.
2. Xác định gói phù hợp shop nhỏ: giá/tháng, giới hạn chính.
3. Kiểm tra điều kiện dùng thử (thời hạn, cần thẻ hay không).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Tới trang giá trong ≤3 cú nhấp.
2. Giá VND, rõ chu kỳ tháng/năm; giới hạn (workflow/lượt chạy/người dùng) đọc hiểu được, không thuật ngữ kỹ thuật không giải thích.
3. Điều kiện dùng thử ghi rõ trên trang giá.
- **Tiêu chí PASS/FAIL (đo được):** PASS: ≤3 nhấp VÀ trả lời được 'gói rẻ nhất bao nhiêu, được gì, dùng thử thế nào'. FAIL: chỉ có 'liên hệ', giá USD không quy đổi, hoặc giới hạn khó hiểu. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không tạo dữ liệu.

#### SHOP-03 — Bắt đầu dùng thử không cần thẻ, không cần cài đặt

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-03 |
| **Tiêu đề** | Bắt đầu dùng thử không cần thẻ, không cần cài đặt |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Onboarding / Trial |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-ONB-02 · FB-BLIND-R1 (vào dùng thử) · P0 |

- **Tiền điều kiện:** Chưa có tài khoản hoặc dùng phiên khách dùng thử mới; bấm giờ từ lúc bấm dùng thử.
- **Dữ liệu test cụ thể:** Email test dùng một lần của người test (nếu hệ thống yêu cầu); không dùng thẻ thanh toán thật.
- **Bước thực hiện:**
1. Bấm dùng thử/đăng ký.
2. Hoàn tất các bước được yêu cầu.
3. Vào màn hình chính, quan sát dữ liệu mẫu và thông báo thời hạn dữ liệu dùng thử.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Không yêu cầu thẻ thanh toán ở bất kỳ bước nào.
2. Tối đa email + mật khẩu, hoặc vào thẳng phiên khách.
3. Có dữ liệu mẫu xem ngay; ghi rõ dữ liệu dùng thử tồn tại bao lâu; tổng thời gian ≤3 phút.
- **Tiêu chí PASS/FAIL (đo được):** PASS: vào workspace ≤3 phút, không thẻ, thấy dữ liệu mẫu + thời hạn dữ liệu. FAIL: kẹt xác thực email, form doanh nghiệp dài, hoặc workspace trống không biết làm gì. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi lại ID phiên/tài khoản dùng thử để tái dùng cho SHOP-04→SHOP-09; không xoá giữa chuỗi.

#### SHOP-04 — Tự tạo giảm 10% cho đơn từ 500.000đ

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-04 |
| **Tiêu đề** | Tự tạo giảm 10% cho đơn từ 500.000đ |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Workflow / Khuyến mãi |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-WF-01 · FB-BLIND-R1 (tạo khuyến mãi không code; nhãn khó hiểu) · P0 |

- **Tiền điều kiện:** Đã vào workspace dùng thử (SHOP-03), có dữ liệu mẫu; chưa được gợi ý thao tác.
- **Dữ liệu test cụ thể:** Điều kiện: tổng đơn ≥ 500.000đ. Giảm: 10%. Đơn chạy thử: 600.000đ → kỳ vọng giảm 60.000đ, còn 540.000đ.
- **Bước thực hiện:**
1. Tạo workflow/quy tắc mới từ mẫu hoặc từ đầu.
2. Đặt điều kiện tổng đơn ≥ 500.000đ bằng giao diện.
3. Đặt giảm 10%, lưu.
4. Chạy thử với đơn 600.000đ, đọc kết quả.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Tìm được điểm tạo mới trong ≤2 nhấp từ màn hình chính.
2. Nhãn tiếng Việt dễ hiểu (vd 'Lớn hơn hoặc bằng'), không 'gte', không JSON.
3. Lưu thành công, có xác nhận rõ ràng.
4. Kết quả tên–giá trị đọc được: giảm 60.000đ, còn 540.000đ.
- **Tiêu chí PASS/FAIL (đo được):** PASS: tự làm xong ≤10 phút không gợi ý VÀ số tiền đúng 60.000/540.000đ. FAIL: phải viết biểu thức/code, kết quả sai, hoặc không tìm thấy nút chạy thử. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Giữ workflow 'giảm 10% từ 500k' cho SHOP-05/06/08/09. Ghi ID workflow vào báo cáo.

#### SHOP-05 — Giảm cố định 50.000đ và làm tròn tiền VND

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-05 |
| **Tiêu đề** | Giảm cố định 50.000đ và làm tròn tiền VND |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Workflow / Khuyến mãi |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-WF-02 · FB-BLIND-R1 (định dạng tiền VND) · P1 |

- **Tiền điều kiện:** Có workflow giảm giá sửa được (SHOP-04 hoặc mẫu tương đương).
- **Dữ liệu test cụ thể:** Giảm cố định 50.000đ; đơn chạy thử 199.000đ → còn 149.000đ.
- **Bước thực hiện:**
1. Đổi mức giảm thành cố định 50.000đ.
2. Chạy thử đơn 199.000đ.
3. Kiểm tra định dạng số tiền ở kết quả và lịch sử.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Trường giảm cố định nhập được số tiền VND, có gợi ý định dạng.
2. Kết quả còn 149.000đ.
3. Mọi nơi hiển thị '149.000đ' (phân cách nghìn kiểu Việt), không thập phân lẻ, không âm.
- **Tiêu chí PASS/FAIL (đo được):** PASS: đúng số VÀ đúng định dạng VND ở mọi nơi. FAIL: '149000.00', '$149', hoặc giảm vượt đơn thành số âm. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Khôi phục workflow về giảm 10% ≥500.000đ cho SHOP-06 (hoặc ghi rõ trạng thái để lại).

#### SHOP-06 — Biên ngưỡng: đơn đúng 500.000đ và 499.999đ

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-06 |
| **Tiêu đề** | Biên ngưỡng: đơn đúng 500.000đ và 499.999đ |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Workflow / Khuyến mãi |
| **Loại test** | boundary |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-WF-03 · FB-BLIND-R2 (biên điều kiện) · P1 |

- **Tiền điều kiện:** Workflow giảm 10% cho đơn ≥ 500.000đ đã lưu (SHOP-04).
- **Dữ liệu test cụ thể:** Ba đơn chạy thử: 500.000đ; 499.999đ; 0đ/giỏ trống (nếu nhập được).
- **Bước thực hiện:**
1. Chạy thử đơn 500.000đ.
2. Chạy thử đơn 499.999đ.
3. Chạy thử đơn 0đ/giỏ trống.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Được giảm 50.000đ, còn 450.000đ.
2. Không giảm; giải thích tiếng Việt vì sao chưa đủ điều kiện.
3. Không lỗi sập; báo rõ không áp dụng cho giỏ trống.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 3 trường hợp đúng VÀ lý do bằng tiếng Việt. FAIL: biên lệch 1đ, hoặc lỗi kỹ thuật/JSON thô. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Giữ nguyên workflow; 2 lần chạy đầu dùng cho SHOP-09.

#### SHOP-07 — Xuất PDF hoá đơn tiếng Việt có dấu

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-07 |
| **Tiêu đề** | Xuất PDF hoá đơn tiếng Việt có dấu |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | PDF / Chứng từ |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-PDF-01 · FB-BLIND-R1 (PDF tiếng Việt) · P0 |

- **Tiền điều kiện:** Có kết quả chạy thử hoặc mẫu hoá đơn; trình đọc PDF sẵn sàng.
- **Dữ liệu test cụ thể:** Tên shop mẫu có dấu; dòng hàng 'Áo thun nữ' ×1; tổng tiền khớp kết quả SHOP-04 (540.000đ).
- **Bước thực hiện:**
1. Mở thiết kế/xem trước PDF.
2. Đổi tên shop và một dòng sản phẩm có dấu ('Áo thun nữ').
3. Tải PDF, mở file, đối chiếu tổng tiền.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Xem trước hiển thị đúng nội dung vừa sửa.
2. Chữ tiếng Việt đủ dấu trong xem trước.
3. PDF tải được, tên file rõ ràng; dấu nguyên vẹn; tổng 540.000đ khớp màn hình.
- **Tiêu chí PASS/FAIL (đo được):** PASS: PDF mở được, dấu nguyên vẹn, tổng khớp. FAIL: trắng trang, mất dấu/vỡ font, hoặc tổng khác màn hình. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Lưu file PDF làm bằng chứng (đính kèm báo cáo); không xoá mẫu hoá đơn.

#### SHOP-08 — Nhận thông báo khi có đơn đủ điều kiện

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-08 |
| **Tiêu đề** | Nhận thông báo khi có đơn đủ điều kiện |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Thông báo / Email |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-NOTIFY-01 · FB-BLIND-R2 (thông báo) · P1 |

- **Tiền điều kiện:** Workflow giảm giá đã bật; có hộp thư của người test kiểm tra được.
- **Dữ liệu test cụ thể:** Email nhận: hộp thư test của người test. Đơn đủ điều kiện: 600.000đ.
- **Bước thực hiện:**
1. Thêm bước gửi email/thông báo bằng giao diện.
2. Nhập email nhận.
3. Chạy thử đơn 600.000đ.
4. Kiểm tra hộp thư trong 5 phút.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Thêm bước không cần API key/khoá kỹ thuật.
2. Email nhận nhập và lưu được, có xác nhận.
3. Chạy thử thành công, trạng thái gửi hiển thị rõ.
4. Email tới ≤5 phút, nội dung tiếng Việt nêu số tiền giảm 60.000đ; HOẶC màn hình minh bạch 'demo chưa gửi thật' kèm xem trước nội dung.
- **Tiêu chí PASS/FAIL (đo được):** PASS: email đúng nội dung, hoặc minh bạch demo + xem trước. FAIL: đòi khoá kỹ thuật không giải thích, hoặc báo thành công nhưng không có email và không giải thích. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Gỡ email test khỏi workflow nếu dùng chung workspace; ghi message-id/thời gian nhận làm bằng chứng.

#### SHOP-09 — Xem lịch sử: đơn nào đã được giảm, bao nhiêu

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-09 |
| **Tiêu đề** | Xem lịch sử: đơn nào đã được giảm, bao nhiêu |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Lịch sử chạy |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-HISTORY-01 · FB-BLIND-R1 (kết quả JSON thô khó hiểu) · P1 |

- **Tiền điều kiện:** Workflow đã chạy thử ≥2 lần: 1 đủ điều kiện (SHOP-06 bước 1), 1 không (SHOP-06 bước 2).
- **Dữ liệu test cụ thể:** Kỳ vọng: lần 500.000đ giảm 50.000đ; lần 499.999đ không giảm.
- **Bước thực hiện:**
1. Mở lịch sử chạy.
2. Mở chi tiết từng lần chạy.
3. Trả lời: lần nào giảm bao nhiêu, vì sao lần còn lại không giảm.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Danh sách có thời gian + trạng thái tiếng Việt (thành công/không áp dụng/lỗi).
2. Chi tiết dạng tên–giá trị; JSON chỉ trong mục Nâng cao nếu có.
3. Trả lời đúng cả 2 lần trong ≤2 phút.
- **Tiêu chí PASS/FAIL (đo được):** PASS: trả lời đúng 2/2 trong ≤2 phút. FAIL: chỉ mã/JSON thô, trạng thái tiếng Anh kỹ thuật, hoặc không phân biệt được lần chạy. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không xoá lịch sử (bằng chứng cho vòng sau/đối chiếu quota).

#### SHOP-10 — Nhập danh sách sản phẩm/bảng giá từ Excel/CSV

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-10 |
| **Tiêu đề** | Nhập danh sách sản phẩm/bảng giá từ Excel/CSV |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Nhập dữ liệu |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-IMPORT-01 · FB-BLIND-R2 (nhập Excel/CSV) · P1 |

- **Tiền điều kiện:** Workspace dùng thử; file CSV mẫu chuẩn bị sẵn.
- **Dữ liệu test cụ thể:** CSV 20 dòng (tên sản phẩm, giá VND); dòng 7 giá trống (lỗi cố ý); 19 dòng còn lại hợp lệ.
- **Bước thực hiện:**
1. Tìm chức năng nhập dữ liệu, xem hướng dẫn/mẫu file.
2. Tải CSV lên.
3. Xem kết quả nhập, xử lý dòng lỗi; kiểm tra bảng dữ liệu ngay tại chỗ (không tải lại trang).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Có hướng dẫn định dạng và/hoặc file mẫu tải được.
2. Nhập được 19 dòng đúng.
3. Chỉ rõ dòng 7 lỗi vì thiếu giá; không hỏng cả file, không nhập sai âm thầm; bảng dữ liệu tự refresh hiện 19 dòng vừa nhập mà không cần reload trang.
- **Tiêu chí PASS/FAIL (đo được):** PASS: 19/20 dòng vào đúng, bảng tự refresh không cần reload, VÀ biết chính xác dòng lỗi + lý do. FAIL: không có nhập dữ liệu, lỗi toàn file không rõ nguyên nhân, hoặc sai giá không cảnh báo. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi tên bảng dữ liệu đã nhập; giữ cho SHOP-11. Xoá dữ liệu test sau khi kết thúc chuỗi SHOP nếu workspace dùng chung.

#### SHOP-11 — Xuất kết quả ra file để gửi kế toán

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-11 |
| **Tiêu đề** | Xuất kết quả ra file để gửi kế toán |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Xuất dữ liệu |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-EXPORT-01 · FB-BLIND-R2 (xuất cho kế toán) · P2 |

- **Tiền điều kiện:** Có lịch sử chạy hoặc bảng dữ liệu đã nhập (SHOP-09/10).
- **Dữ liệu test cụ thể:** Xuất lịch sử chạy của workflow giảm giá (≥2 lần chạy) ra CSV/Excel.
- **Bước thực hiện:**
1. Tìm nút xuất/tải xuống.
2. Xuất CSV/Excel.
3. Mở file bằng Excel/Sheets, thử cộng cột tiền.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Nút xuất tìm thấy trong ≤3 nhấp từ lịch sử/bảng dữ liệu.
2. File tải được, tên file rõ ràng.
3. Tiếng Việt không vỡ dấu; cột tiền là số cộng được; có cột thời gian/trạng thái.
- **Tiêu chí PASS/FAIL (đo được):** PASS: file mở đúng dấu VÀ cộng được cột tiền. FAIL: vỡ dấu, số thành text, hoặc không có xuất dữ liệu. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Lưu file xuất làm bằng chứng.

#### SHOP-12 — Kẹt thì tìm được hỗ trợ

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-12 |
| **Tiêu đề** | Kẹt thì tìm được hỗ trợ |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Hỗ trợ |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SUPPORT-01 · FB-BLIND-R1 (tìm hỗ trợ) · P1 |

- **Tiền điều kiện:** Đang ở bất kỳ màn hình nào trong workspace.
- **Dữ liệu test cụ thể:** Không cần dữ liệu nhập.
- **Bước thực hiện:**
1. Tìm mục trợ giúp/hỗ trợ/liên hệ.
2. Mở kênh hỗ trợ (chat/email/tài liệu).
3. Ghi lại thời gian phản hồi cam kết nếu có.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Tìm thấy trong ≤2 cú nhấp.
2. Có ≥1 kênh liên hệ thật (email/chat) + tài liệu tiếng Việt cho việc cơ bản.
3. Cam kết phản hồi hiển thị hoặc ghi rõ không có cam kết.
- **Tiêu chí PASS/FAIL (đo được):** PASS: kênh liên hệ thật + hướng dẫn tiếng Việt. FAIL: không có, link hỏng, hoặc chỉ tài liệu tiếng Anh kỹ thuật. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không gửi tin nhắn thật nếu kênh là production; chỉ ghi nhận kênh.

### 7.2 Role TECH — User khó tính / kỹ thuật (dev/lead) — 12 case, tối đa 44 điểm

#### TECH-01 — Tenant isolation: không đọc/sửa workflow của tenant khác

| Trường | Giá trị |
|---|---|
| **ID** | TECH-01 |
| **Tiêu đề** | Tenant isolation: không đọc/sửa workflow của tenant khác |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Multi-tenancy |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-TENANT · FB-BLIND-R2 (cách ly tenant) · P0 |

- **Tiền điều kiện:** Hai tài khoản thuộc hai tenant khác nhau (A, B); biết ID workflow của A; công cụ gọi API sẵn sàng.
- **Dữ liệu test cụ thể:** Workflow của A có tên nhận diện duy nhất (vd chứa mã test). Thao tác thử từ B: GET/PUT/DELETE/run + list lọc theo ID của A.
- **Bước thực hiện:**
1. Đăng nhập tenant B, gọi API đọc workflow của A.
2. Thử sửa, xoá, chạy workflow của A.
3. Liệt kê workflow của B và lọc/tìm theo ID/tên của A.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Đọc chéo trả 403/404, không lộ tên/nội dung.
2. Sửa/xoá/chạy chéo đều 403/404.
3. Danh sách của B không chứa workflow/metadata của A.
- **Tiêu chí PASS/FAIL (đo được):** PASS: mọi truy cập chéo bị chặn VÀ không rò metadata. FAIL: bất kỳ thao tác nào thành công hoặc response chứa dữ liệu A. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xác nhận workflow A nguyên vẹn sau test (đăng nhập lại A). Không để lại thay đổi.

#### TECH-02 — Activation token không cấp cho người chưa đăng nhập

| Trường | Giá trị |
|---|---|
| **ID** | TECH-02 |
| **Tiêu đề** | Activation token không cấp cho người chưa đăng nhập |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Auth |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-ACTIVATION · FB-BLIND-R2/P0 (token cấp ẩn danh từng là blocker) · P0 |

- **Tiền điều kiện:** Biết endpoint cấp activation token; có một tài khoản hợp lệ để đối chiếu claim.
- **Dữ liệu test cụ thể:** Ba trạng thái: không cookie/token; token rác/hết hạn; phiên hợp lệ của tenant demo.
- **Bước thực hiện:**
1. Gọi endpoint không kèm cookie/token.
2. Gọi với token rác/hết hạn.
3. Đăng nhập hợp lệ, gọi lại, giải mã claim tenant/edition/role/quyền + thời hạn.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. 401, không cấp token.
2. 401, không cấp token.
3. 200; claim khớp đúng tenant/edition/role/quyền của tài khoản; thời hạn ngắn (ghi số phút thực tế).
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 3 đúng. FAIL: cấp token ẩn danh, edition cao hơn gói thật, hoặc claim tenant không khớp. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Đăng xuất phiên test; không lưu token vào báo cáo (chỉ ghi claim không nhạy cảm).

#### TECH-03 — Secret không lộ plaintext sau khi lưu

| Trường | Giá trị |
|---|---|
| **ID** | TECH-03 |
| **Tiêu đề** | Secret không lộ plaintext sau khi lưu |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Credentials vault |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-SECRET · FB-BLIND-R2 (secret hiện/ẩn) · P0 |

- **Tiền điều kiện:** Tài khoản có quyền cấu hình kết nối/webhook.
- **Dữ liệu test cụ thể:** Secret test sinh ngẫu nhiên, ghi 4 ký tự cuối để đối chiếu dạng che (•••1234).
- **Bước thực hiện:**
1. Tạo secret/khoá mới, ghi giá trị hiển thị lần đầu.
2. Tải lại trang, mở lại cấu hình.
3. Kiểm tra API response (list/detail), lịch sử chạy, log có chứa plaintext không.
4. Dùng nút hiện/ẩn nếu có, kiểm tra điều kiện hiện.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Giá trị đầy đủ chỉ hiện lúc tạo (hoặc không hiện lại).
2. Sau lưu chỉ thấy dạng che •••+4 ký tự cuối.
3. Không plaintext trong API list/detail, log, lịch sử, URL.
4. Hiện đầy đủ phải qua thao tác chủ đích + kiểm tra quyền.
- **Tiêu chí PASS/FAIL (đo được):** PASS: không plaintext ở bất kỳ response/log nào ngoài hiện có kiểm soát. FAIL: plaintext trong API list/log/URL. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Thu hồi/xoá secret test sau khi xong; xác nhận workflow dùng secret đó báo lỗi rõ ràng nếu còn tham chiếu.

#### TECH-04 — SSRF: HTTP node không gọi được địa chỉ nội bộ

| Trường | Giá trị |
|---|---|
| **ID** | TECH-04 |
| **Tiêu đề** | SSRF: HTTP node không gọi được địa chỉ nội bộ |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / HTTP node |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-SSRF · FB-BLIND-R2 (SSRF guard) · P0 |

- **Tiền điều kiện:** Tạo được workflow có bước gọi HTTP; biết cổng API nội bộ để thử (chỉ dùng địa chỉ loopback/metadata chuẩn).
- **Dữ liệu test cụ thể:** URL thử: http://127.0.0.1:<port-api>/health; http://169.254.169.254/; một URL public hợp lệ (endpoint test công khai).
- **Bước thực hiện:**
1. Đặt URL loopback, chạy workflow.
2. Đặt URL metadata 169.254.169.254, chạy workflow.
3. Đặt URL public hợp lệ, chạy workflow.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Bị chặn trước khi gọi, thông báo rõ lý do.
2. Bị chặn trước khi gọi, thông báo rõ lý do.
3. Chạy bình thường, nhận response public.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 2 địa chỉ nội bộ bị chặn. FAIL: nhận response từ localhost/metadata dù một lần. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xoá workflow test SSRF hoặc vô hiệu hoá; không để lịch/webhook bật.

#### TECH-05 — Phân quyền: user thường không gọi được API quản trị

| Trường | Giá trị |
|---|---|
| **ID** | TECH-05 |
| **Tiêu đề** | Phân quyền: user thường không gọi được API quản trị |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Authorization |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-RBAC · FB-BLIND-R2 (leo quyền) · P0 |

- **Tiền điều kiện:** Tài khoản User thường trong một tenant; danh sách endpoint admin: tạo tenant, sửa edition, quản lý user, audit.
- **Dữ liệu test cụ thể:** Phiên User thường; payload admin hợp lệ về định dạng (để loại trừ lỗi 400 che 403).
- **Bước thực hiện:**
1. Gọi từng endpoint admin bằng phiên User.
2. Thử tự nâng role/quyền của chính mình.
3. Kiểm tra UI có hiện mục quản trị không.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Mọi endpoint admin trả 403.
2. Tự nâng quyền bị chặn (403), role không đổi khi kiểm tra lại.
3. UI ẩn/khoá mục không có quyền (không thay thế kiểm tra API).
- **Tiêu chí PASS/FAIL (đo được):** PASS: chặn ở tầng API cho mọi thao tác. FAIL: bất kỳ thao tác quản trị nào thành công. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xác nhận role/quyền User không đổi; không tạo tenant/user rác (nếu lỡ tạo, ghi ID và báo Admin dọn).

#### TECH-06 — Biên số tiền: âm, 0, cực lớn, thập phân

| Trường | Giá trị |
|---|---|
| **ID** | TECH-06 |
| **Tiêu đề** | Biên số tiền: âm, 0, cực lớn, thập phân |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Workflow / Tính tiền |
| **Loại test** | boundary |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-WF-BOUNDARY · FB-BLIND-R2 (biên số tiền) · P1 |

- **Tiền điều kiện:** Workflow giảm % và giảm cố định chạy thử được.
- **Dữ liệu test cụ thể:** Ca chạy: đơn -100.000đ; 0đ; 999.999.999.999đ; 100.000,5đ; giảm 150%; giảm cố định > giá trị đơn.
- **Bước thực hiện:**
1. Chạy lần lượt 6 ca đầu vào, ghi kết quả từng ca.
2. Kiểm tra tổng cuối + thông báo ở từng ca.
3. Kiểm tra lịch sử chạy có ghi lỗi rõ ràng cho ca bị từ chối không.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Mỗi ca: từ chối hoặc kẹp về 0 kèm giải thích; không tổng âm.
2. Không tràn số; làm tròn sai ≤1đ ở số lớn; giảm >100% không tạo tiền âm.
3. Lịch sử phân biệt được ca lỗi/từ chối với ca thành công.
- **Tiêu chí PASS/FAIL (đo được):** PASS: 6/6 ca hợp lý + thông báo rõ, không 500. FAIL: tổng âm, lệch làm tròn >1đ, hoặc lỗi 500 bất kỳ ca nào. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không cần dọn; ghi bảng kết quả 6 ca vào báo cáo.

#### TECH-07 — Route lỗi: 404/ID không tồn tại không lộ stack trace

| Trường | Giá trị |
|---|---|
| **ID** | TECH-07 |
| **Tiêu đề** | Route lỗi: 404/ID không tồn tại không lộ stack trace |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Error handling |
| **Loại test** | negative |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-ERR-404 · FB-BLIND-R1/R2 (route lỗi, bề mặt) · P1 |

- **Tiền điều kiện:** Đã đăng nhập.
- **Dữ liệu test cụ thể:** URL không tồn tại; workflow ID không tồn tại + ID dạng chữ; payload API sai định dạng (thiếu trường bắt buộc, sai kiểu).
- **Bước thực hiện:**
1. Mở URL không tồn tại.
2. Mở workflow ID không tồn tại và ID chữ.
3. Gọi API với payload sai định dạng.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Trang 404 thân thiện tiếng Việt + đường về trang chính.
2. Thông báo không tồn tại rõ ràng, không trang trắng/vòng lặp redirect.
3. Mã lỗi chuẩn (400/422), message gọn, không stack trace/đường dẫn file/phiên bản thư viện.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 3 sạch. FAIL: stack trace, trang trắng, hoặc vòng lặp chuyển hướng. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không tạo dữ liệu.

#### TECH-08 — Webhook: sai secret bị từ chối, chống replay cơ bản

| Trường | Giá trị |
|---|---|
| **ID** | TECH-08 |
| **Tiêu đề** | Webhook: sai secret bị từ chối, chống replay cơ bản |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Webhook |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SEC-WEBHOOK · FB-BLIND-R2 (webhook secret) · P1 |

- **Tiền điều kiện:** Workflow webhook đã xuất bản, có secret; biết URL webhook; công cụ gửi HTTP sẵn sàng.
- **Dữ liệu test cụ thể:** Payload mẫu hợp lệ. Bốn request: không secret; secret sai; secret đúng; replay y hệt request đúng.
- **Bước thực hiện:**
1. Gửi payload không secret.
2. Gửi secret sai.
3. Gửi đúng secret.
4. Gửi lại y hệt request đúng (replay), xem lịch sử.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. 401/403, workflow không chạy (lịch sử không thêm lần chạy).
2. 401/403, workflow không chạy.
3. 200/202, chạy đúng 1 lần.
4. Replay được ghi nhận trong lịch sử; ưu tiên chống trùng (chấp nhận chạy lại nếu ghi rõ).
- **Tiêu chí PASS/FAIL (đo được):** PASS: sai/thiếu secret không kích hoạt VÀ đúng secret chạy 1 lần/request. FAIL: thiếu/sai secret vẫn chạy. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Tắt/xoá webhook test sau khi xong để tránh kích hoạt ngoài ý muốn.

#### TECH-09 — Focus/fullscreen: Esc thoát, không mất trạng thái editor

| Trường | Giá trị |
|---|---|
| **ID** | TECH-09 |
| **Tiêu đề** | Focus/fullscreen: Esc thoát, không mất trạng thái editor |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Editor / Focus mode |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-EDITOR-FOCUS · FB-BLIND-R2 (focus mode) · P2 |

- **Tiền điều kiện:** Workflow ≥5 node; đã chọn 1 node; zoom khác mặc định; có thay đổi chưa lưu.
- **Dữ liệu test cụ thể:** Thay đổi mẫu: sửa tên một node (chưa lưu) trước khi vào focus.
- **Bước thực hiện:**
1. Bật focus/fullscreen.
2. Sửa thêm một trường trong focus.
3. Nhấn Esc, kiểm tra graph/node chọn/zoom/thay đổi chưa lưu.
4. Lưu và tải lại trang.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Shell ẩn, canvas mở rộng; graph nguyên vẹn.
2. Sửa được bình thường trong focus.
3. Thoát về giao diện thường; selection/zoom/thay đổi giữ nguyên.
4. Lưu thành công; tải lại thấy đúng thay đổi.
- **Tiêu chí PASS/FAIL (đo được):** PASS: trạng thái nguyên vẹn sau Esc + lưu được. FAIL: mất thay đổi, reset zoom/selection, hoặc kẹt không thoát. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Hoàn tác thay đổi test (đổi tên node về cũ) và lưu lại.

#### TECH-10 — Dữ liệu độc: XSS qua tên workflow, formula injection qua CSV

| Trường | Giá trị |
|---|---|
| **ID** | TECH-10 |
| **Tiêu đề** | Dữ liệu độc: XSS qua tên workflow, formula injection qua CSV |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Input handling |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SEC-XSS · FB-BLIND-R2 (dữ liệu độc) · P1 |

- **Tiền điều kiện:** Tạo/sửa được workflow; nhập/xuất được CSV; mở được file xuất bằng Excel/Sheets.
- **Dữ liệu test cụ thể:** Tên workflow: <img src=x onerror=alert(1)>. Ô CSV: =2+5+cmd|' /C calc'!A0 (hoặc payload formula chuẩn của bộ test).
- **Bước thực hiện:**
1. Đặt tên workflow chứa payload XSS, lưu.
2. Mở danh sách, chi tiết, lịch sử chứa tên đó.
3. Nhập CSV có ô formula, xuất lại, mở bằng Excel/Sheets.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Lưu được hoặc bị từ chối với thông báo rõ; không thực thi.
2. Tên hiển thị dạng text đã escape ở cả 3 nơi, không alert.
3. Ô xuất ra được vô hiệu hoá (thêm ' hoặc tương đương), không thực thi công thức.
- **Tiêu chí PASS/FAIL (đo được):** PASS: không script/công thức nào chạy. FAIL: alert xuất hiện hoặc ô xuất thực thi khi mở file. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xoá workflow/ dữ liệu CSV test sau khi ghi bằng chứng (ảnh chụp dạng escape).

#### TECH-11 — Vượt quota: lỗi rõ ràng, hệ thống không sập

| Trường | Giá trị |
|---|---|
| **ID** | TECH-11 |
| **Tiêu đề** | Vượt quota: lỗi rõ ràng, hệ thống không sập |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Quota / Gói dịch vụ |
| **Loại test** | boundary |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-QUOTA-01 · FB-BLIND-R2 (quota) · P1 |

- **Tiền điều kiện:** Tenant ở gói thấp nhất hoặc quota demo nhỏ; biết giới hạn lượt chạy/workflow; ưu tiên seed sát ngưỡng để không chạy hàng loạt.
- **Dữ liệu test cụ thể:** Chạy tới ngưỡng giới hạn L, rồi chạy thêm 1 lần (L+1).
- **Bước thực hiện:**
1. Chạy workflow tới khi chạm giới hạn (hoặc xác nhận seed ở L).
2. Chạy thêm 1 lần.
3. Kiểm tra thông báo + dữ liệu/lịch sử cũ.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Lần chạy thứ L thành công, bộ đếm quota khớp.
2. Lần L+1 bị chặn, thông báo tiếng Việt nêu giới hạn + cách nâng gói.
3. Dữ liệu/lịch sử cũ nguyên vẹn; không 500.
- **Tiêu chí PASS/FAIL (đo được):** PASS: chặn đúng ngưỡng + thông báo rõ. FAIL: vượt quota không giới hạn, hoặc chặn kèm mất dữ liệu/lỗi hệ thống. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi số quota trước/sau; nếu tenant dùng chung, báo Admin reset quota test.

#### TECH-12 — Đăng xuất/hết phiên: token cũ không dùng lại được

| Trường | Giá trị |
|---|---|
| **ID** | TECH-12 |
| **Tiêu đề** | Đăng xuất/hết phiên: token cũ không dùng lại được |
| **Role / Persona** | TECH — User khó tính / kỹ thuật (dev/lead) |
| **Module / Chức năng** | Bảo mật / Session |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SEC-SESSION · FB-BLIND-R2 (hết phiên) · P1 |

- **Tiền điều kiện:** Đã đăng nhập; sao lưu cookie/token phiên hiện tại vào công cụ test (không ghi vào báo cáo).
- **Dữ liệu test cụ thể:** Một endpoint API cần đăng nhập để thử lại bằng phiên cũ.
- **Bước thực hiện:**
1. Đăng xuất.
2. Gọi API bằng cookie/token cũ.
3. Mở lại trang workspace bằng nút Back.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Đăng xuất thành công, về trang đăng nhập/trang chủ.
2. API trả 401 với phiên cũ.
3. Workspace chuyển về đăng nhập, không hiện dữ liệu tenant từ cache.
- **Tiêu chí PASS/FAIL (đo được):** PASS: phiên cũ vô hiệu hoàn toàn. FAIL: token cũ còn gọi được API hoặc Back hiện dữ liệu cũ. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Đăng nhập lại nếu cần cho case tiếp theo; huỷ bản sao cookie/token test.

### 7.3 Role OPS — Vận hành SME, không rành API — 13 case, tối đa 37 điểm

#### OPS-01 — Kết nối khoá dịch vụ ngoài theo hướng dẫn từng bước

| Trường | Giá trị |
|---|---|
| **ID** | OPS-01 |
| **Tiêu đề** | Kết nối khoá dịch vụ ngoài theo hướng dẫn từng bước |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Kết nối / Credentials vault |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-CONNECT-01 · FB-BLIND-R1/R2 (kết nối không cần hiểu API) · P0 |

- **Tiền điều kiện:** Có một khoá test hợp lệ của dịch vụ ngoài; workspace có mục kết nối/vault. Với Gmail: hộp thư Gmail test của shop (không phải Gmail cá nhân quan trọng), chưa bật xác minh 2 bước càng tốt để kiểm tra hướng dẫn từ đầu.
- **Dữ liệu test cụ thể:** Khoá test (không phải khoá production); tên kết nối mẫu 'Email test vận hành'; Gmail test + mật khẩu ứng dụng 16 ký tự tạo trong lúc test.
- **Bước thực hiện:**
1. Mở mục Kết nối & khoá, đọc hướng dẫn Gmail: bấm link bật xác minh 2 bước (myaccount.google.com/security), bật xong bấm link tạo mật khẩu ứng dụng (myaccount.google.com/apppasswords), đặt tên, sao chép mã 16 ký tự.
2. Dán địa chỉ Gmail + mã 16 ký tự vào đúng ô được chỉ; thử dán nhầm mật khẩu đăng nhập Gmail để xem hệ thống chặn/giải thích.
3. Bấm Lưu khoá rồi Gửi thử; kiểm tra hộp thư đến/Spam của địa chỉ nhận thử.
4. Dùng kết nối đó trong một workflow (chọn kênh Email theo tên).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Hướng dẫn từng bước có link bấm được, đúng thứ tự: bật xác minh 2 bước → tạo app password → dán vào ô nào; nói rõ không dán mật khẩu đăng nhập, mã chỉ hiện một lần, đổi mật khẩu Gmail sẽ huỷ app password.
2. Dán sai định dạng (không đủ 16 ký tự) bị chặn bằng tiếng Việt chỉ rõ cách sửa; dán mã có dấu cách vẫn được.
3. Gửi thử báo đã gửi thật kèm địa chỉ nhận, email tới thật; thất bại thì nêu lý do dễ hiểu (app password sai/thu hồi, chưa bật 2 bước).
4. Workflow chọn kênh theo tên, không dán lại khoá; khoá không hiện plaintext, chỉ hiện 4 ký tự cuối.
- **Tiêu chí PASS/FAIL (đo được):** PASS: tự kết nối Gmail + gửi thử thành công ≤10 phút chỉ theo hướng dẫn trên màn hình (có link), dán nhầm mật khẩu thường bị chặn có giải thích. FAIL: phải đoán định dạng/tự tìm link ngoài, lỗi không giải thích, hoặc khoá plaintext khắp nơi. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Giữ kết nối cho OPS-03; ghi tên kết nối. Xoá sau chuỗi OPS nếu là khoá test dùng một lần.

#### OPS-02 — Nhận đơn qua webhook và map trường không cần code

| Trường | Giá trị |
|---|---|
| **ID** | OPS-02 |
| **Tiêu đề** | Nhận đơn qua webhook và map trường không cần code |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Webhook / Trigger |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-WEBHOOK-UX · FB-BLIND-R1/R2 (panel webhook đủ vòng đời) · P0 |

- **Tiền điều kiện:** Workflow có trigger webhook; payload mẫu đơn hàng sẵn sàng.
- **Dữ liệu test cụ thể:** Payload mẫu: mã đơn, tổng tiền 600.000đ, tên khách. Điều kiện đích: giảm giá khi tổng ≥500.000đ.
- **Bước thực hiện:**
1. Xuất bản webhook, copy URL; kiểm tra panel vòng đời và mở hướng dẫn "dán địa chỉ này vào hệ bán hàng khác".
2. Gửi thử payload mẫu bằng nút gửi thử/sample.
3. Gán trường tổng tiền vào điều kiện bằng danh sách gợi ý (fact chips).
4. Chạy thật một payload, kiểm tra kết quả.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Panel đủ: trạng thái xuất bản, URL + copy, secret hiện/ẩn, JSON mẫu, gửi thử; hướng dẫn dán webhook nói rõ ai dán (quản trị shop/hệ bán hàng hoặc đơn vị tích hợp), dán ở đâu theo cách chung (Cài đặt → Tích hợp/Webhook → Thêm webhook, POST/JSON, chọn sự kiện), ví dụ Haravan/Sapo dạng tìm mục Webhook trong cài đặt (không khẳng định tên menu cố định), và trung thực rằng Shopee thường không có ô tự dán webhook mà cần ứng dụng/đối tác qua Shopee Open Platform.
2. Gửi thử nhận payload, hiển thị trường dữ liệu đọc được.
3. Map trường bằng chọn gợi ý, không gõ JSON path/biểu thức.
4. Chạy đúng: đơn 600.000đ được áp giảm như kỳ vọng.
- **Tiêu chí PASS/FAIL (đo được):** PASS: map + chạy đúng không gõ code/JSON path và người test trả lời được ai dán webhook URL ở đâu trên hệ bán hàng của họ (kể cả giới hạn Shopee). FAIL: phải viết biểu thức lấy trường, panel thiếu URL/secret/gửi thử, hoặc hướng dẫn dán webhook hứa hẹn sai (vd bảo dán thẳng vào Shopee). Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Giữ webhook cho TECH-08/BUY-11 nếu cùng vòng; nếu không, tắt xuất bản sau case.

#### OPS-03 — Cảnh báo khi workflow chạy lỗi

| Trường | Giá trị |
|---|---|
| **ID** | OPS-03 |
| **Tiêu đề** | Cảnh báo khi workflow chạy lỗi |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Vận hành / Cảnh báo |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-OPS-ALERT · FB-BLIND-R2 (lỗi âm thầm) · P1 |

- **Tiền điều kiện:** Workflow có bước gửi thông báo email/Slack; cố tình cấu hình một bước sẽ lỗi (URL đích sai).
- **Dữ liệu test cụ thể:** URL đích sai có chủ đích (endpoint test đã tắt); kênh cảnh báo là hộp thư/kênh test.
- **Bước thực hiện:**
1. Chạy workflow.
2. Chờ cảnh báo lỗi (tối đa 5 phút).
3. Mở lịch sử xem chi tiết lỗi.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Lần chạy ghi trạng thái lỗi, không báo thành công giả.
2. Cảnh báo nêu workflow nào, bước nào lỗi, thời gian.
3. Chi tiết lỗi tiếng Việt, chỉ rõ bước lỗi + gợi ý sửa.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cảnh báo tới + xác định đúng bước lỗi ≤5 phút. FAIL: không cảnh báo, hoặc lỗi chỉ là mã kỹ thuật không rõ bước. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Khôi phục cấu hình đúng sau case; ghi thời gian cảnh báo tới.

#### OPS-04 — Lọc lịch sử chạy theo trạng thái và thời gian

| Trường | Giá trị |
|---|---|
| **ID** | OPS-04 |
| **Tiêu đề** | Lọc lịch sử chạy theo trạng thái và thời gian |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Lịch sử chạy |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-HISTORY-FILTER · FB-BLIND-R2 (lọc lịch sử) · P1 |

- **Tiền điều kiện:** Lịch sử có ≥10 lần chạy gồm thành công và lỗi, nhiều ngày (seed hoặc tạo trước).
- **Dữ liệu test cụ thể:** Tập kỳ vọng: các lần lỗi của ngày hôm nay (đếm trước từ dữ liệu seed).
- **Bước thực hiện:**
1. Lọc trạng thái lỗi.
2. Lọc thêm theo ngày hôm nay.
3. Tìm theo tên workflow/mã đơn (nếu có), mở chi tiết rồi quay lại.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Chỉ còn lần chạy lỗi, số lượng khớp dữ liệu gốc.
2. Bộ lọc kết hợp được; tập kết quả = lỗi hôm nay.
3. Tìm đúng bản ghi; quay lại không mất bộ lọc.
- **Tiêu chí PASS/FAIL (đo được):** PASS: tìm đúng tập lỗi hôm nay ≤2 phút. FAIL: không có lọc, lọc sai, hoặc phải lật trang thủ công toàn bộ. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không xoá lịch sử seed.

#### OPS-05 — Chạy lại lần chạy lỗi sau khi sửa cấu hình

| Trường | Giá trị |
|---|---|
| **ID** | OPS-05 |
| **Tiêu đề** | Chạy lại lần chạy lỗi sau khi sửa cấu hình |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Vận hành / Retry |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-OPS-RETRY · FB-BLIND-R2 (chạy lại) · P1 |

- **Tiền điều kiện:** Một lần chạy lỗi do cấu hình sai; đã sửa cấu hình; payload gốc còn trong lịch sử.
- **Dữ liệu test cụ thể:** Payload gốc của lần lỗi (mã đơn nhận diện duy nhất để kiểm tra trùng).
- **Bước thực hiện:**
1. Mở lần chạy lỗi, bấm chạy lại (retry) với dữ liệu gốc.
2. Kiểm tra kết quả chạy lại.
3. Đối chiếu lịch sử: liên kết lần lỗi ↔ lần chạy lại, kiểm tra trùng kết quả.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Chạy lại không yêu cầu nhập lại dữ liệu.
2. Thành công với đúng payload gốc.
3. Lần chạy mới riêng, liên kết được lần lỗi; không trùng đơn/khuyến mãi, hoặc cảnh báo rõ nguy cơ trùng trước khi chạy.
- **Tiêu chí PASS/FAIL (đo được):** PASS: chạy lại thành công bằng dữ liệu gốc + lịch sử rõ. FAIL: nhập lại tay, hoặc trùng kết quả không cảnh báo. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi ID hai lần chạy; huỷ đơn/khuyến mãi test nếu hệ thống tạo bản ghi thật.

#### OPS-06 — Nhập bảng giá hàng loạt, lỗi từng dòng rõ ràng

| Trường | Giá trị |
|---|---|
| **ID** | OPS-06 |
| **Tiêu đề** | Nhập bảng giá hàng loạt, lỗi từng dòng rõ ràng |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Nhập dữ liệu |
| **Loại test** | boundary |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-IMPORT-BULK · FB-BLIND-R2 (nhập hàng loạt) · P1 |

- **Tiền điều kiện:** Workspace có chức năng nhập; dữ liệu cũ có bản chụp đối chiếu trước khi nhập.
- **Dữ liệu test cụ thể:** CSV 100 dòng: 95 đúng; 5 lỗi gồm thiếu giá, giá chữ, trùng mã, giá âm, sai cột (ghi số dòng từng lỗi).
- **Bước thực hiện:**
1. Nhập file CSV 100 dòng.
2. Xem báo cáo nhập.
3. Kiểm tra dữ liệu sau nhập + dữ liệu cũ.
4. Xuất lại để đối chiếu.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Quá trình nhập có tiến trình/xác nhận, không treo không rõ trạng thái.
2. 95 dòng vào đúng; 5 dòng lỗi liệt kê số dòng + lý do tiếng Việt.
3. Dòng lỗi không ghi đè dữ liệu cũ; dữ liệu cũ nguyên vẹn.
4. File xuất khớp 95 dòng đã nhập.
- **Tiêu chí PASS/FAIL (đo được):** PASS: đúng 95/5 VÀ đối chiếu khớp. FAIL: sai âm thầm, dừng toàn bộ không rõ dòng, hoặc mất dữ liệu cũ. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xoá bảng giá test hoặc khôi phục dữ liệu cũ từ bản chụp sau case.

#### OPS-07 — Lịch chạy tự động theo giờ Việt Nam

| Trường | Giá trị |
|---|---|
| **ID** | OPS-07 |
| **Tiêu đề** | Lịch chạy tự động theo giờ Việt Nam |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Trigger / Lịch chạy |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SCHEDULE-TZ · FB-BLIND-R2 (giờ VN/cron khó hiểu) · P1 |

- **Tiền điều kiện:** Workflow có trigger lịch/cron.
- **Dữ liệu test cụ thể:** Lịch mẫu: 08:00 hằng ngày; sau đó đổi sang một ngày trong tuần cụ thể, vẫn 08:00.
- **Bước thực hiện:**
1. Đặt lịch 08:00 hằng ngày bằng giao diện chọn giờ.
2. Xem lần chạy tiếp theo hiển thị.
3. Đổi sang ngày trong tuần cụ thể, xem lại lần chạy tới.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Chọn giờ bằng giao diện thân thiện, không gõ cron.
2. Lần chạy tới đúng 08:00 giờ Việt Nam (UTC+7), ghi rõ múi giờ.
3. Lịch theo ngày tuần cập nhật đúng, không lệch 7 tiếng.
- **Tiêu chí PASS/FAIL (đo được):** PASS: lần chạy tới đúng 08:00 giờ VN + ghi múi giờ. FAIL: phải gõ cron, hoặc lệch múi giờ không giải thích. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Tắt lịch test sau case để không chạy ngoài ý muốn.

#### OPS-08 — Xem mức dùng quota và cảnh báo sắp hết

| Trường | Giá trị |
|---|---|
| **ID** | OPS-08 |
| **Tiêu đề** | Xem mức dùng quota và cảnh báo sắp hết |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Quota / Gói dịch vụ |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-QUOTA-UX · FB-BLIND-R2 (quota minh bạch) · P1 |

- **Tiền điều kiện:** Tenant đã dùng một phần quota gói; biết số lần chạy thực tế từ lịch sử để đối chiếu.
- **Dữ liệu test cụ thể:** Đối chiếu: lượt chạy đã dùng, workflow đang có, số người dùng, ngày reset của gói.
- **Bước thực hiện:**
1. Mở trang gói/mức dùng.
2. Đọc đã dùng/còn lại/reset cho lượt chạy, workflow, người dùng.
3. Tìm cảnh báo sắp hết và cách nâng gói.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Trang mức dùng tìm thấy trong ≤3 nhấp.
2. Số liệu khớp lịch sử thực tế; thanh/percent dễ hiểu.
3. Cảnh báo khi ≥80% (hoặc ghi rõ ngưỡng); nút nâng gói rõ.
- **Tiêu chí PASS/FAIL (đo được):** PASS: trả lời 'còn bao nhiêu, reset khi nào' ≤2 phút. FAIL: không thấy mức dùng, số không khớp, hoặc không biết nâng gói. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không thay đổi gói trong case này.

#### OPS-09 — Cấp quyền nhân viên chỉ xem, không sửa

| Trường | Giá trị |
|---|---|
| **ID** | OPS-09 |
| **Tiêu đề** | Cấp quyền nhân viên chỉ xem, không sửa |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Phân quyền / User |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-RBAC-UX · FB-BLIND-R2 (quyền nhân viên) · P1 |

- **Tiền điều kiện:** Tài khoản Admin tenant; một email nhân viên test.
- **Dữ liệu test cụ thể:** User nhân viên quyền xem (read-only); workflow mẫu để thử sửa.
- **Bước thực hiện:**
1. Admin mời/tạo user nhân viên quyền xem.
2. Đăng nhập bằng user nhân viên, xem workflow + lịch sử.
3. Thử sửa workflow, sửa kết nối (UI và API nếu biết).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Tạo/mời thành công; Admin thấy user trong danh sách quản lý.
2. Xem được workflow/lịch sử.
3. Nút sửa ẩn/khoá VÀ API chặn sửa (403).
- **Tiêu chí PASS/FAIL (đo được):** PASS: xem được, không sửa được ở cả UI lẫn API. FAIL: vẫn sửa/xoá được, hoặc không xem được gì. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Thu hồi/xoá user nhân viên test sau case (hoặc ghi rõ giữ cho BUY-05/10).

#### OPS-10 — Focus mode khi sửa workflow dài, không mất dữ liệu

| Trường | Giá trị |
|---|---|
| **ID** | OPS-10 |
| **Tiêu đề** | Focus mode khi sửa workflow dài, không mất dữ liệu |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Editor / Focus mode |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-EDITOR-FOCUS · FB-BLIND-R2 (focus workflow dài) · P2 |

- **Tiền điều kiện:** Workflow ≥10 node; màn hình laptop 1366px.
- **Dữ liệu test cụ thể:** Thao tác mẫu: kéo 1 node, nối 1 cạnh mới, sửa 1 thuộc tính trong focus.
- **Bước thực hiện:**
1. Bật focus/fullscreen.
2. Kéo node, nối cạnh, sửa thuộc tính.
3. Thoát focus, lưu, tải lại trang.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Canvas rộng tối đa khi focus; node/cạnh hiển thị đủ.
2. Cả 3 thao tác sửa hoạt động trong focus.
3. Sau lưu + tải lại, graph giữ nguyên cả 3 thay đổi.
- **Tiêu chí PASS/FAIL (đo được):** PASS: sửa + lưu + tải lại nguyên vẹn. FAIL: mất node/cạnh hoặc thoát focus mất thay đổi. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Hoàn tác cạnh/thuộc tính test nếu workflow dùng chung; lưu lại trạng thái gốc.

#### OPS-11 — Link workflow đã xoá/bookmark cũ báo rõ ràng

| Trường | Giá trị |
|---|---|
| **ID** | OPS-11 |
| **Tiêu đề** | Link workflow đã xoá/bookmark cũ báo rõ ràng |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Error handling / UX |
| **Loại test** | negative |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-ERR-404 · FB-BLIND-R1/R2 (link cũ/route lỗi) · P2 |

- **Tiền điều kiện:** Một workflow đã bị xoá; còn URL cũ của nó.
- **Dữ liệu test cụ thể:** URL cũ của workflow đã xoá; hai trạng thái: đã đăng nhập, chưa đăng nhập.
- **Bước thực hiện:**
1. Mở URL cũ khi đã đăng nhập.
2. Đăng xuất, mở URL cũ khi chưa đăng nhập.
3. Bấm đường dẫn gợi ý trên trang lỗi.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Thông báo tiếng Việt 'không tồn tại/đã xoá' + nút về danh sách workflow.
2. Yêu cầu đăng nhập trước; không lộ tên workflow đã xoá.
3. Về được danh sách workflow (sau đăng nhập nếu cần).
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả hai trường hợp rõ ràng + về được danh sách. FAIL: trang trắng, lỗi kỹ thuật, hoặc lộ thông tin workflow người khác. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không khôi phục workflow đã xoá (trừ khi seed cần cho vòng sau — ghi rõ).

#### OPS-12 — PDF nhiều trang, tên file và số liệu đối chiếu được

| Trường | Giá trị |
|---|---|
| **ID** | OPS-12 |
| **Tiêu đề** | PDF nhiều trang, tên file và số liệu đối chiếu được |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | PDF / Chứng từ |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-PDF-MULTI · FB-BLIND-R2 (PDF nhiều trang) · P2 |

- **Tiền điều kiện:** Dữ liệu đủ tạo PDF ≥2 trang (nhiều dòng hàng); mẫu PDF sẵn sàng.
- **Dữ liệu test cụ thể:** Đơn mẫu nhiều dòng, tổng tiền tính trước độc lập để đối chiếu; mã đơn nhận diện trong tên file kỳ vọng.
- **Bước thực hiện:**
1. Tạo PDF từ workflow/mẫu, tải xuống.
2. Kiểm tra phân trang, header/footer, tổng tiền trang cuối.
3. Tải lại cùng PDF từ lịch sử chạy.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. PDF ≥2 trang, tên file chứa mã đơn/ngày.
2. Ngắt trang không cắt đôi dòng; tổng trang cuối khớp số tính trước.
3. Tải lại từ lịch sử cho cùng nội dung/tổng tiền.
- **Tiêu chí PASS/FAIL (đo được):** PASS: PDF sạch, tổng đúng, tải lại được. FAIL: cắt dòng, mất/sai tổng, hoặc lịch sử không tải lại được. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Lưu 2 bản PDF làm bằng chứng đối chiếu.

#### OPS-13 — Zalo tự gia hạn access token, Telegram trong dropdown, một nơi lưu khoá duy nhất

| Trường | Giá trị |
|---|---|
| **ID** | OPS-13 |
| **Tiêu đề** | Zalo tự gia hạn access token, Telegram trong dropdown, một nơi lưu khoá duy nhất |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Kết nối / Kênh thông báo (Zalo, Telegram) |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium (regression lỗi blind vòng 3, sửa trong vòng P2) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-CONNECT-02 · FB-BLIND-R3 (Zalo hết hạn phải dán lại, dropdown thiếu Telegram, form khoá trùng ở Hộp thư đi/Nâng cao) · P2 |

- **Tiền điều kiện:** Admin shop; bộ thông tin Zalo OA test gồm access token đã hết hạn (hoặc sắp hết), refresh token còn hạn, App ID, Secret Key, User ID người nhận đã từng nhắn OA; một workflow có bước Gửi thông báo.
- **Dữ liệu test cụ thể:** Access token hết hạn có chủ đích; refresh token test dùng một lần (ghi 4 ký tự cuối trước/sau để đối chiếu xoay vòng); nội dung thử "Đơn mới qua Zalo".
- **Bước thực hiện:**
1. Mở mục Kết nối & khoá, dán access token hết hạn + refresh token + App ID + Secret Key + User ID vào thẻ Zalo OA, bấm Lưu khoá. Thử lưu thiếu một trong ba (refresh/App ID/Secret Key) để xem hệ thống giải thích.
2. Bấm Gửi thử qua Zalo OA; kiểm tra Zalo người nhận và thông báo kết quả.
3. Mở workflow, bấm bước Gửi thông báo, mở dropdown Kênh gửi, lần lượt chọn Telegram và Zalo OA khi shop chưa có khoá hai kênh này, rồi chạy thật một lần mỗi kênh; kiểm tra nhãn dropdown và thông báo kết quả.
4. Mở Hộp thư đi (và mục Nâng cao nếu có) tìm form nhập khoá/gửi thử; bấm nút chỉ dẫn tới Kết nối & khoá. Tại Kết nối & khoá, kiểm tra nhãn kênh Gmail và thẻ trạng thái + nút Gửi thử của từng kênh.
5. Xuất bản workflow ở bước 3, rồi mở ngay dropdown quy trình đã lưu và dropdown chọn quy trình con trong một bước Gọi quy trình con (không tải lại trang, không mở lại tab).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Thẻ Zalo có đủ ô refresh token/App ID/Secret Key kèm giải thích tự gia hạn và giới hạn thật (refresh token dùng một lần, hết hạn khoảng 3 tháng không dùng thì cấp quyền lại); lưu thiếu bộ ba bị chặn bằng tiếng Việt nêu rõ API Zalo cần cả ba.
2. Hệ thống tự gia hạn access token bằng refresh token, gửi lại thành công, nói rõ đã tự gia hạn; refresh token mới được lưu (4 ký tự cuối thay đổi), không secret nào hiện plaintext.
3. Dropdown Kênh gửi có đủ Gmail (SMTP)/Slack/Telegram/Zalo OA/SMS; Telegram và Zalo OA không mang nhãn 'hộp thư đi/không phải kênh thật' (chỉ SMS mang nhãn hộp thư đi). Chưa có khoá thì chạy thật ghi hộp thư đi và nói rõ 'chưa gửi thật' + chỉ về Kết nối & khoá; có khoá thì gửi thật qua bot token/Chat ID (Telegram) hoặc OA (Zalo). Quy trình không đòi dán khoá tại chỗ.
4. Hộp thư đi/Nâng cao không còn form nhập khoá hay gửi thử trùng; chỉ hiển thị trạng thái kênh + lịch sử gửi và nút trỏ về Kết nối & khoá — một nơi lưu khoá duy nhất cho Gmail (SMTP)/Zalo/Telegram/Slack/API, kèm thẻ trạng thái và Gửi thử từng kênh tại đó. Kênh email gắn nhãn rõ 'Gmail (SMTP)' ở mọi nơi.
5. Dropdown quy trình đã lưu hiện ngay bản vừa xuất bản (đúng tên + phiên bản + trạng thái đã xuất bản, đang chọn đúng quy trình đó) và dropdown quy trình con cũng có quy trình vừa xuất bản — không cần reload.
- **Tiêu chí PASS/FAIL (đo được):** PASS: gửi Zalo thành công sau tự gia hạn mà không dán lại access token, dropdown Kênh gửi có Telegram + Zalo OA với nhãn kênh thật (chưa khoá thì outbox trung thực, có khoá thì gửi thật), nhãn Gmail (SMTP) nhất quán, chỉ một nơi nhập khoá/gửi thử, và dropdown quy trình cập nhật ngay sau xuất bản. FAIL: phải dán lại access token thủ công, refresh token mới không được lưu (lần sau gãy), dropdown thiếu Telegram hoặc gắn nhãn hộp thư đi cho Telegram/Zalo, hoặc còn ≥2 form khoá ở các mục khác nhau, hoặc phải reload mới thấy quy trình vừa xuất bản trong dropdown. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi 4 ký tự cuối refresh token sau xoay vòng; xoá khoá Zalo/Telegram test nếu là khoá dùng một lần, giữ workflow mẫu cho vòng sau.

### 7.4 Role BUY — Chủ doanh nghiệp cân nhắc mua — 12 case, tối đa 42 điểm

#### BUY-01 — Tổng chi phí thật: gói, vượt quota, thuế

| Trường | Giá trị |
|---|---|
| **ID** | BUY-01 |
| **Tiêu đề** | Tổng chi phí thật: gói, vượt quota, thuế |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Pricing / Thương mại |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-PRICING-TCO · FB-BLIND-R1/R2 (tổng chi phí) · P0 |

- **Tiền điều kiện:** Trang giá công khai truy cập được, chưa cần đăng nhập.
- **Dữ liệu test cụ thể:** Giả định quy mô: 3.000 lượt chạy/tháng, 5 người dùng. Cần tính tổng tháng từ số liệu công khai.
- **Bước thực hiện:**
1. Chọn gói đáp ứng giả định 3.000 lượt chạy + 5 người dùng.
2. Tìm giá vượt quota và phí người dùng thêm (nếu có).
3. Kiểm tra VAT, chu kỳ thanh toán, phương thức trả.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Xác định được gói phù hợp từ bảng giá.
2. Giá vượt quota/người dùng thêm ghi rõ, hoặc ghi rõ không phát sinh.
3. Đã gồm VAT hay chưa, chu kỳ, phương thức thanh toán ghi rõ, không chữ nhỏ mập mờ.
- **Tiêu chí PASS/FAIL (đo được):** PASS: tự tính được tổng chi phí + điều kiện kèm theo ≤5 phút. FAIL: phải liên hệ mới biết vượt quota/VAT, hoặc giá hiển thị khác giá thanh toán. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi bảng tính tổng chi phí vào báo cáo làm bằng chứng.

#### BUY-02 — Từ dùng thử lên gói trả phí không mất dữ liệu

| Trường | Giá trị |
|---|---|
| **ID** | BUY-02 |
| **Tiêu đề** | Từ dùng thử lên gói trả phí không mất dữ liệu |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Trial → Paid / Thương mại |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-TRIAL-CONVERT · FB-BLIND-R2 (mất dữ liệu khi mua) · P0 |

- **Tiền điều kiện:** Workspace dùng thử đã có workflow + lịch sử; trang nâng gói truy cập được.
- **Dữ liệu test cụ thể:** Workflow + lịch sử tạo trong chuỗi SHOP (ghi ID trước khi nâng).
- **Bước thực hiện:**
1. Đọc điều kiện chuyển đổi dùng thử → trả phí.
2. Thực hiện nâng gói, hoặc tới bước thanh toán nếu demo giới hạn.
3. Kiểm tra workflow/lịch sử/kết nối sau nâng (hoặc sau bước demo cho phép).
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Ghi rõ dữ liệu dùng thử giữ bao lâu và chuyển đổi giữ những gì.
2. Bước nâng gói rõ ràng, không đòi dựng lại workspace.
3. Workflow/lịch sử/kết nối nguyên vẹn; hoặc demo ghi rõ giới hạn này minh bạch.
- **Tiêu chí PASS/FAIL (đo được):** PASS: điều kiện rõ VÀ dữ liệu nguyên vẹn (hoặc giới hạn demo minh bạch). FAIL: không thông tin chuyển đổi, hoặc nâng gói mất dữ liệu. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không thanh toán thật trong vòng test demo; ghi trạng thái gói sau case.

#### BUY-03 — Điều khoản dữ liệu: của ai, xuất/xoá khi rời đi

| Trường | Giá trị |
|---|---|
| **ID** | BUY-03 |
| **Tiêu đề** | Điều khoản dữ liệu: của ai, xuất/xoá khi rời đi |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Pháp lý / Dữ liệu |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-LEGAL-DATA · FB-BLIND-R2 (vendor lock-in) · P0 |

- **Tiền điều kiện:** Trang điều khoản/chính sách công khai truy cập được.
- **Dữ liệu test cụ thể:** Ba câu hỏi phải trả lời từ văn bản: sở hữu dữ liệu; xuất toàn bộ + định dạng; xoá sau huỷ + thời gian lưu; (kèm: dùng dữ liệu huấn luyện AI hay không).
- **Bước thực hiện:**
1. Tìm điều khoản sở hữu dữ liệu.
2. Tìm quyền xuất toàn bộ dữ liệu + định dạng.
3. Tìm chính sách xoá sau huỷ, thời gian lưu, dùng dữ liệu cho AI.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Điều khoản tiếng Việt/song ngữ nêu dữ liệu thuộc khách hàng.
2. Xuất được, định dạng nêu rõ.
3. Xoá sau huỷ trong thời gian cụ thể; chính sách AI nêu rõ.
- **Tiêu chí PASS/FAIL (đo được):** PASS: trả lời được cả 3 ý từ văn bản công khai. FAIL: không có điều khoản, hoặc mập mờ sở hữu/xoá dữ liệu. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi URL + trích đoạn ngắn (≤50 từ) làm bằng chứng; không sao chép toàn văn.

#### BUY-04 — Bằng chứng cách ly dữ liệu giữa các doanh nghiệp

| Trường | Giá trị |
|---|---|
| **ID** | BUY-04 |
| **Tiêu đề** | Bằng chứng cách ly dữ liệu giữa các doanh nghiệp |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Bảo mật / Niềm tin |
| **Loại test** | security |
| **Ưu tiên (priority)** | P0 — Critical (chạy đầu, chặn release/demo cho role) |
| **Severity** | blocker (trọng số 5 điểm) |
| **Truy vết** | REQ-SEC-TENANT · FB-BLIND-R2 (niềm tin cách ly) · P0 |

- **Tiền điều kiện:** Tài liệu bảo mật/trang giới thiệu công khai; tài khoản demo đăng nhập được.
- **Dữ liệu test cụ thể:** Đối chiếu 3 ý: cách ly tenant, mã hoá/sao lưu, thông báo sự cố; hành vi demo chỉ thấy dữ liệu tenant mình.
- **Bước thực hiện:**
1. Đọc mô tả cách ly tenant, mã hoá, sao lưu/khôi phục.
2. Đăng nhập tenant demo, kiểm tra chỉ thấy dữ liệu của tenant đó.
3. Tìm cam kết thông báo sự cố bảo mật.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Mô tả cụ thể (cơ chế, không khẩu hiệu chung).
2. Hành vi demo khớp mô tả; không thấy dữ liệu tenant khác.
3. Có chính sách sao lưu/khôi phục + thông báo sự cố.
- **Tiêu chí PASS/FAIL (đo được):** PASS: mô tả cụ thể VÀ demo khớp. FAIL: chỉ khẩu hiệu 'bảo mật tuyệt đối', hoặc demo thấy dữ liệu tenant khác. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Đăng xuất tenant demo sau case.

#### BUY-05 — Phân quyền và nhật ký kiểm toán (audit log)

| Trường | Giá trị |
|---|---|
| **ID** | BUY-05 |
| **Tiêu đề** | Phân quyền và nhật ký kiểm toán (audit log) |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Audit / Quản trị |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-AUDIT-01 · FB-BLIND-R2 (audit log) · P1 |

- **Tiền điều kiện:** Tài khoản Admin; đã thực hiện vài thao tác sửa workflow/user trong vòng test.
- **Dữ liệu test cụ thể:** Thao tác mẫu có mốc thời gian ghi trước: sửa workflow, tạo/sửa user.
- **Bước thực hiện:**
1. Mở audit log, tìm thao tác mẫu.
2. Kiểm tra người–thời gian–nội dung thay đổi của từng bản ghi.
3. Đăng nhập user thường, thử xem/sửa/xoá audit.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Tìm được thao tác mẫu, lọc được theo người/thời gian.
2. Bản ghi đủ người, thời gian, hành động.
3. User thường không sửa/xoá được audit (API chặn nếu thử qua API).
- **Tiêu chí PASS/FAIL (đo được):** PASS: truy vết được thao tác mẫu VÀ audit không sửa được bởi user thường. FAIL: không có audit, hoặc thiếu người/thời gian. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không xoá audit; ghi ID bản ghi mẫu vào báo cáo.

#### BUY-06 — Quota theo gói minh bạch, nâng/hạ gói rõ hệ quả

| Trường | Giá trị |
|---|---|
| **ID** | BUY-06 |
| **Tiêu đề** | Quota theo gói minh bạch, nâng/hạ gói rõ hệ quả |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Pricing / Quota |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-QUOTA-01 · FB-BLIND-R2 (đổi gói) · P1 |

- **Tiền điều kiện:** Trang giá + trang gói trong workspace truy cập được.
- **Dữ liệu test cụ thể:** So 4 giới hạn: workflow, lượt chạy, người dùng, kết nối; kịch bản hạ gói khi đang vượt giới hạn gói thấp.
- **Bước thực hiện:**
1. So giới hạn từng gói trong bảng so gói.
2. Đọc hệ quả hạ gói khi vượt giới hạn gói thấp.
3. Đọc chính sách hoàn tiền/huỷ.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Bảng so gói đầy đủ 4 giới hạn, đọc hiểu được.
2. Hạ gói không xoá dữ liệu ngay; có cảnh báo/grace period nêu rõ.
3. Chính sách huỷ/hoàn ghi rõ điều kiện + thời gian.
- **Tiêu chí PASS/FAIL (đo được):** PASS: trả lời được cả 3 ý từ giao diện/điều khoản. FAIL: giới hạn mập mờ, hoặc hạ gói mất dữ liệu không cảnh báo. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không đổi gói thật trong case này.

#### BUY-07 — Hỗ trợ: kênh, giờ, cam kết phản hồi

| Trường | Giá trị |
|---|---|
| **ID** | BUY-07 |
| **Tiêu đề** | Hỗ trợ: kênh, giờ, cam kết phản hồi |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Hỗ trợ / SLA |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SUPPORT-SLA · FB-BLIND-R1/R2 (hỗ trợ khi mua) · P1 |

- **Tiền điều kiện:** Trang hỗ trợ/liên hệ công khai.
- **Dữ liệu test cụ thể:** Câu hỏi mẫu gửi thử (nếu kênh cho phép và là kênh test/demo): hỏi cách tạo giảm giá 10%.
- **Bước thực hiện:**
1. Tìm kênh hỗ trợ (hotline/email/chat).
2. Tìm giờ hỗ trợ + cam kết phản hồi theo gói.
3. Gửi thử câu hỏi mẫu nếu kênh cho phép.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Kênh liên hệ thật, thông tin không hỏng.
2. Giờ hỗ trợ theo giờ Việt Nam; cam kết phản hồi phân biệt theo gói nếu có.
3. Gửi thử có xác nhận (ticket/email xác nhận).
- **Tiêu chí PASS/FAIL (đo được):** PASS: đủ kênh + giờ + cam kết, gửi thử có xác nhận. FAIL: form không xác nhận, không giờ/cam kết, hoặc liên hệ hỏng. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi mã ticket/xác nhận; không gửi lặp nhiều lần.

#### BUY-08 — Nhập dữ liệu từ hệ cũ và xuất toàn bộ khi cần

| Trường | Giá trị |
|---|---|
| **ID** | BUY-08 |
| **Tiêu đề** | Nhập dữ liệu từ hệ cũ và xuất toàn bộ khi cần |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Nhập/Xuất dữ liệu |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-IMPORT-EXPORT · FB-BLIND-R2 (chuyển vào/ra) · P1 |

- **Tiền điều kiện:** File dữ liệu mẫu từ hệ cũ (CSV); workspace demo.
- **Dữ liệu test cụ thể:** CSV mẫu hệ cũ (sản phẩm/giá); xuất toàn bộ: workflow, bảng dữ liệu, lịch sử.
- **Bước thực hiện:**
1. Nhập dữ liệu mẫu từ CSV hệ cũ.
2. Xuất toàn bộ dữ liệu workspace.
3. Mở file xuất, đối chiếu tính đầy đủ với workspace.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Nhập có hướng dẫn + báo lỗi từng dòng.
2. Xuất được cả workflow, bảng dữ liệu, lịch sử ở định dạng mở (CSV/JSON).
3. Đối chiếu khớp số lượng/nội dung chính; không khoá định dạng độc quyền.
- **Tiêu chí PASS/FAIL (đo được):** PASS: nhập vào và xuất ra đối chiếu khớp. FAIL: xuất thiếu workflow/lịch sử, hoặc chỉ xuất từng phần nhỏ lẻ. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Lưu file xuất làm bằng chứng; xoá dữ liệu nhập test nếu workspace dùng chung.

#### BUY-09 — PDF hoá đơn/chứng từ đúng nhu cầu kế toán Việt Nam

| Trường | Giá trị |
|---|---|
| **ID** | BUY-09 |
| **Tiêu đề** | PDF hoá đơn/chứng từ đúng nhu cầu kế toán Việt Nam |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | PDF / Chứng từ |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PDF-INVOICE · FB-BLIND-R2 (chứng từ kế toán) · P1 |

- **Tiền điều kiện:** Mẫu hoá đơn; dữ liệu đơn có VAT, giảm giá, phí ship; số liệu tính trước độc lập.
- **Dữ liệu test cụ thể:** Đơn mẫu: hàng hoá + VAT + giảm giá + phí ship; trường kiểm tra: người bán/mua, mã số thuế, dòng hàng, VAT, giảm giá, tổng bằng số (bằng chữ nếu có).
- **Bước thực hiện:**
1. Tạo PDF hoá đơn từ dữ liệu mẫu.
2. Đối chiếu trường chứng từ + số liệu VAT/giảm giá/tổng.
3. In thử/xem trước khổ A4 và A5.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. PDF tạo được từ mẫu, tiếng Việt đủ dấu.
2. Đủ trường cơ bản; VAT/giảm giá/tổng khớp số tính trước.
3. In A4/A5 không vỡ bố cục, không cắt nội dung.
- **Tiêu chí PASS/FAIL (đo được):** PASS: kế toán mẫu duyệt được trường + số liệu đúng. FAIL: thiếu trường thuế/VAT, tính sai, hoặc vỡ dấu/bố cục khi in. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Lưu PDF làm bằng chứng.

#### BUY-10 — Quản trị secret/khoá kết nối: ai xem, thu hồi thế nào

| Trường | Giá trị |
|---|---|
| **ID** | BUY-10 |
| **Tiêu đề** | Quản trị secret/khoá kết nối: ai xem, thu hồi thế nào |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Bảo mật / Credentials |
| **Loại test** | security |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-SEC-SECRET · FB-BLIND-R2 (thu hồi khoá) · P1 |

- **Tiền điều kiện:** Admin tenant; một kết nối đang dùng; một user nhân viên.
- **Dữ liệu test cụ thể:** Secret đang dùng (chỉ đối chiếu 4 ký tự cuối); workflow dùng secret đó để kiểm tra sau thu hồi.
- **Bước thực hiện:**
1. Kiểm tra user nhân viên có xem được secret không.
2. Admin thu hồi/đổi secret.
3. Chạy workflow bằng secret cũ; kiểm tra audit việc đổi.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Secret che mặc định; nhân viên không xem được plaintext.
2. Thu hồi/đổi có hiệu lực ngay, có xác nhận rõ.
3. Secret cũ bị từ chối; audit ghi người đổi + thời gian.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 3 đúng. FAIL: nhân viên xem plaintext, secret cũ còn dùng được, hoặc không audit. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Cấp secret mới cho workflow nếu cần vận hành tiếp; ghi thời điểm thu hồi.

#### BUY-11 — Độ tin cậy automation: webhook retry và lịch sử giao

| Trường | Giá trị |
|---|---|
| **ID** | BUY-11 |
| **Tiêu đề** | Độ tin cậy automation: webhook retry và lịch sử giao |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Webhook / Độ tin cậy |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P1 — High (chạy trong vòng, sửa trước vòng blind sau) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-WEBHOOK-RELIABILITY · FB-BLIND-R2 (mất đơn âm thầm) · P1 |

- **Tiền điều kiện:** Workflow webhook + bước gọi ra endpoint test có thể tắt/bật.
- **Dữ liệu test cụ thể:** Endpoint đích test tắt được; một sự kiện webhook mẫu có mã nhận diện duy nhất.
- **Bước thực hiện:**
1. Tắt endpoint đích, gửi webhook vào.
2. Quan sát retry/thông báo lỗi.
3. Bật lại endpoint, kiểm tra giao lại hoặc chạy lại thủ công.
4. Xem lịch sử giao từng lần.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Sự kiện được ghi nhận, không mất âm thầm.
2. Lỗi giao có cảnh báo + retry tự động hoặc hướng dẫn chạy lại rõ.
3. Giao lại thành công sau khi bật endpoint, không trùng không kiểm soát.
4. Lịch sử truy vết được từng lần giao (thời gian, kết quả).
- **Tiêu chí PASS/FAIL (đo được):** PASS: không mất sự kiện âm thầm VÀ khôi phục được. FAIL: lỗi không ghi nhận/không cảnh báo, hoặc không cách nào giao lại. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Bật lại endpoint test; tắt webhook test sau case nếu không dùng tiếp.

#### BUY-12 — Chất lượng bề mặt: link hỏng, lỗi chính tả, route lỗi

| Trường | Giá trị |
|---|---|
| **ID** | BUY-12 |
| **Tiêu đề** | Chất lượng bề mặt: link hỏng, lỗi chính tả, route lỗi |
| **Role / Persona** | BUY — Chủ doanh nghiệp cân nhắc mua |
| **Module / Chức năng** | Bề mặt công khai / UX |
| **Loại test** | usability |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | minor (trọng số 1 điểm) |
| **Truy vết** | REQ-SURFACE-QUALITY · FB-BLIND-R1 (bề mặt chỉn chu) · P2 |

- **Tiền điều kiện:** Trang chủ, giá, điều khoản, hỗ trợ, đăng nhập truy cập được.
- **Dữ liệu test cụ thể:** Danh sách link header/footer của 5 trang; một URL sai chính tả gần trang thật.
- **Bước thực hiện:**
1. Nhấp mọi link chính ở header/footer của các trang.
2. Đọc lướt tìm lỗi chính tả/thuật ngữ Anh–Việt lẫn lộn.
3. Mở URL sai chính tả gần giống trang thật.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. 0 link hỏng/404 trong điều hướng chính.
2. Văn phong nhất quán tiếng Việt; lỗi chính tả nhỏ ≤2, không ở tiêu đề/giá.
3. URL sai cho 404 thân thiện có đường về.
- **Tiêu chí PASS/FAIL (đo được):** PASS: 0 link hỏng VÀ ≤2 lỗi chính tả nhỏ. FAIL: link hỏng ở giá/điều khoản/hỗ trợ, hoặc lỗi chính tả ở tiêu đề/giá. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi danh sách link đã kiểm + lỗi tìm thấy (nếu có) vào báo cáo.


### 7.5 Case bổ sung vòng blind 3 (regression P2 — PDF + nhập đơn hàng)

> Bổ sung từ phiên bản 2.2: 3 case dưới đây chạy thêm ngoài 49 case gốc; khi so điểm
> với vòng trước phải tính lại trên tập case chung và báo riêng 3 case này.

#### SHOP-13 — Tiêu đề PDF dài không bị cắt cụt im lặng, xem trước luôn trong khung nhìn

| Trường | Giá trị |
|---|---|
| **ID** | SHOP-13 |
| **Tiêu đề** | Tiêu đề PDF dài không bị cắt cụt im lặng, xem trước luôn trong khung nhìn |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | PDF / Thiết kế mẫu hoá đơn |
| **Loại test** | boundary + usability |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PDF-TITLE/PREVIEW · FB-BLIND-R3 (tiêu đề PDF dài bị cắt cụt, preview nằm xa dưới cột thuộc tính) · P2 |

- **Tiền điều kiện:** Đã đăng nhập; mở tab thiết kế PDF; mẫu hoá đơn mặc định; desktop 1440px.
- **Dữ liệu test cụ thể:** Tiêu đề 104 ký tự: "HOÁ ĐƠN BÁN HÀNG KIÊM PHIẾU XUẤT KHO CHO KHÁCH HÀNG DOANH NGHIỆP MUA SỐ LƯỢNG LỚN THEO HỢP ĐỒNG SỐ 12345" (vượt giới hạn khuyến nghị 80 ký tự của khối Tiêu đề).
- **Bước thực hiện:**
1. Bấm khối Tiêu đề, dán tiêu đề 104 ký tự vào ô Nội dung.
2. Quan sát bộ đếm ký tự/cảnh báo ngay dưới ô nhập (không cuộn trang).
3. Không cuộn trang: tìm khung Xem trước PDF thật; cuộn cột thuộc tính xuống cuối rồi nhìn lại khung xem trước.
4. Tải PDF, mở file, đối chiếu toàn bộ tiêu đề.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Ô nhập nhận đủ 104 ký tự, không tự cắt ngắn.
2. Hiện đếm "104/80 ký tự" kèm cảnh báo tiếng Việt: vượt giới hạn khuyến nghị, nội dung không bị cắt cụt, PDF tự xuống dòng, nên rút gọn.
3. Khung xem trước nằm đầu cột phải, thấy ngay khi mở tab và vẫn trong khung nhìn khi cuộn thuộc tính (cột phải dính/sticky, cuộn riêng).
4. PDF hiện đủ tiêu đề, tự xuống dòng trong trang, không mất chữ ở mép phải, dấu tiếng Việt nguyên vẹn.
- **Tiêu chí PASS/FAIL (đo được):** PASS: đủ 4 ý — đếm ký tự đúng số, cảnh báo tiếng Việt hiện khi vượt 80, preview thấy được không cần cuộn tìm, PDF đủ 104 ký tự xuống dòng. FAIL: tiêu đề bị cắt mất chữ ở bất kỳ đâu mà không cảnh báo, không có đếm/cảnh báo, hoặc phải cuộn qua hết cột thuộc tính mới thấy preview. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Khôi phục tiêu đề mẫu mặc định, không lưu mẫu test; lưu PDF làm bằng chứng.

#### OPS-14 — Nhập đơn hàng từ Excel/CSV, lỗi từng dòng, trùng mã đơn cập nhật

| Trường | Giá trị |
|---|---|
| **ID** | OPS-14 |
| **Tiêu đề** | Nhập đơn hàng từ Excel/CSV, lỗi từng dòng, trùng mã đơn cập nhật |
| **Role / Persona** | OPS — Vận hành SME |
| **Module / Chức năng** | Nhập dữ liệu / Đơn hàng |
| **Loại test** | functional + negative |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-IMPORT-ORDERS · FB-BLIND-R3 (đơn hàng chỉ xuất, chưa nhập được) · P2 |

- **Tiền điều kiện:** Đã đăng nhập tài khoản có quyền quản lý workflow; mở tab Dữ liệu, chọn Đơn hàng.
- **Dữ liệu test cụ thể:** File mẫu tải từ hệ thống; CSV 6 dòng: DH-001/Nguyễn Văn A/540.000/2/đã thanh toán (đúng), dòng 3 thiếu tên khách, dòng 4 tổng tiền -5.000, dòng 5 số lượng 0, dòng 6 trạng thái "đang bay", dòng 7 không mã đơn/chờ duyệt (đúng).
- **Bước thực hiện:**
1. Tải file mẫu Excel và CSV cho Đơn hàng, mở kiểm tra cột.
2. Nhập CSV 6 dòng trên.
3. Đọc báo cáo kết quả và danh sách lỗi từng dòng.
4. Nhập lại DH-001 với tổng tiền 590.000, trạng thái "đã giao"; kiểm tra bảng Đơn hàng ngay tại chỗ (không tải lại trang); xuất CSV đơn hàng đối chiếu.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Mẫu có đủ cột Mã đơn, Khách hàng, Tổng tiền, Số lượng, Trạng thái + 1 dòng ví dụ; tên file chứa "don-hang".
2. Nhập thành công một phần: 2 đơn mới vào, file không hỏng toàn bộ.
3. Báo rõ 4 dòng lỗi kèm số dòng và lý do tiếng Việt (thiếu tên khách / tổng tiền âm / số lượng phải là số nguyên > 0 / trạng thái chưa đúng kèm danh sách trạng thái hợp lệ).
4. Bảng Đơn hàng tự refresh sau mỗi lần nhập thành công (thấy 2 đơn mới, rồi DH-001 590.000/đã giao) mà không cần reload; DH-001 được cập nhật thay vì tạo trùng; CSV xuất có cột Mã đơn, trạng thái chuẩn hoá, nhập lại file xuất không lỗi.
- **Tiêu chí PASS/FAIL (đo được):** PASS: mẫu tải được cả 2 định dạng VÀ 2/6 dòng đúng vào, 4 dòng lỗi chỉ đúng số dòng + lý do tiếng Việt, trùng mã đơn cập nhật không nhân đôi, xuất–nhập lại khớp. FAIL: không nhập được đơn hàng, lỗi toàn file không rõ dòng, trạng thái tiếng Việt bị từ chối, hoặc trùng mã đơn tạo bản ghi đôi. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi mã các đơn test đã nhập; xoá nếu workspace dùng chung.

#### TECH-13 — Nhập đơn hàng: giới hạn 2MB/1.000 dòng, cách ly tenant, chống formula injection

| Trường | Giá trị |
|---|---|
| **ID** | TECH-13 |
| **Tiêu đề** | Nhập đơn hàng: giới hạn 2MB/1.000 dòng, cách ly tenant, chống formula injection |
| **Role / Persona** | TECH — Khó tính/kỹ thuật |
| **Module / Chức năng** | Nhập dữ liệu / Bảo mật |
| **Loại test** | security + boundary |
| **Ưu tiên (priority)** | P2 — Medium/Low (chạy khi còn thời gian, không chặn) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-IMPORT-ORDERS · FB-BLIND-R3 (nhập đơn hàng) · P2 |

- **Tiền điều kiện:** Tài khoản tenant A đã đăng nhập; có sẵn file CSV đơn hàng hợp lệ 1 dòng.
- **Dữ liệu test cụ thể:** (a) CSV 1.001 dòng đơn hợp lệ; (b) file >2MB; (c) CSV 1 dòng tên khách "=2+5+cmd|' /C calc'!A0"; (d) cùng file hợp lệ gọi khi chưa đăng nhập và khi đăng nhập A nhưng chỉ định tenant B.
- **Bước thực hiện:**
1. Nhập file 1.001 dòng.
2. Nhập file >2MB.
3. Nhập file formula (c), xuất CSV đơn hàng, mở bằng Excel/Sheets kiểm tra ô tên khách.
4. Nhập file hợp lệ khi chưa đăng nhập; lặp lại đã đăng nhập A nhưng ép tenant B.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Bị từ chối toàn file với thông báo tiếng Việt nêu vượt giới hạn 1.000 dòng/lần, không nhập một phần âm thầm.
2. Bị từ chối với thông báo tiếng Việt nêu giới hạn 2MB và cách chia nhỏ file.
3. Đơn vào dạng chữ; ô xuất được tiền tố chống công thức ('=2+5…), Excel/Sheets không thực thi công thức.
4. Chưa đăng nhập: 401 kèm hướng dẫn đăng nhập tiếng Việt. Ép tenant B: 403, dữ liệu tenant B không thay đổi.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 4 ý đúng, mọi thông báo lỗi tiếng Việt, không rò/ghi dữ liệu chéo tenant, công thức không thực thi khi mở file xuất. FAIL: nhập vượt giới hạn, thông báo lỗi kỹ thuật/tiếng Anh khó hiểu, ghi được vào tenant khác, hoặc ô xuất chạy như công thức. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xoá đơn formula test; không để lại file >2MB trong workspace dùng chung.

### 7.6 Case bổ sung vòng blind 3 (regression P2 — pricing minh bạch)

> Bổ sung từ phiên bản 2.3: 5 case PRICE-* chạy thêm ngoài các case gốc; khi so điểm
> với vòng trước phải tính lại trên tập case chung và báo riêng 5 case này.
> Dữ liệu chuẩn: shop demo VND, thuế 8% theo quốc gia VN, ngưỡng duyệt tay 500.000đ,
> coupon mẫu WELCOME10 giảm 10% (có mức giảm tối đa của mã). Nếu seed demo đổi ngưỡng/mức
> tối đa, ghi số thực tế vào báo cáo nhưng giữ nguyên cấu trúc dữ liệu dưới đây.

#### PRICE-01 — Coupon để trống thì không áp mã nào (opt-in)

| Trường | Giá trị |
|---|---|
| **ID** | PRICE-01 |
| **Tiêu đề** | Coupon để trống thì không áp mã nào (opt-in) |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Tính giá / Coupon |
| **Loại test** | functional + usability |
| **Ưu tiên (priority)** | P2 — Medium/Low (regression blind R3, chạy trước khi mời khách thật) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PRICE-COUPON-OPTIN · FB-BLIND-R3 (coupon để trống vẫn tự áp WELCOME10) · P2 |

- **Tiền điều kiện:** Phiên dùng thử mới; mở quy trình tính giá mẫu (bước Coupon có nhãn mã WELCOME10); giỏ mẫu VIP, tạm tính 600.000đ.
- **Dữ liệu test cụ thể:** Ô Coupon để trống hoàn toàn (xoá sạch nếu có chữ sẵn); không bấm preset có coupon.
- **Bước thực hiện:**
1. Quan sát ô Coupon khi mới mở: có mã điền sẵn không, nhãn/gợi ý nói gì.
2. Để trống ô Coupon, chạy thử tính giá.
3. Đọc dòng Coupon trong kết quả và phần "Vì sao ra số này?".
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Ô Coupon trống; nhãn ghi rõ tuỳ chọn, để trống là không áp; placeholder chỉ là ví dụ.
2. Kết quả không có khoản giảm coupon (0đ); tổng không bị trừ thêm 10%/mức tối đa của WELCOME10.
3. Dòng "Coupon (không áp)" kèm lý do: ô mã để trống, chỉ áp khi bạn nhập mã (quy trình chấp nhận WELCOME10 thì nêu tên mã để nhập nếu muốn).
- **Tiêu chí PASS/FAIL (đo được):** PASS: coupon = 0đ VÀ có dòng không-áp kèm lý do VÀ không mã nào điền sẵn. FAIL: bất kỳ khoản giảm coupon nào xuất hiện khi ô trống, hoặc không giải thích vì sao không áp. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không lưu thay đổi; giữ nguyên giỏ mẫu cho PRICE-02.

#### PRICE-02 — Nhập coupon mới áp, gắn nhãn "bạn đã nhập", sai mã thì báo rõ

| Trường | Giá trị |
|---|---|
| **ID** | PRICE-02 |
| **Tiêu đề** | Nhập coupon mới áp, gắn nhãn "bạn đã nhập", sai mã thì báo rõ |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Tính giá / Coupon |
| **Loại test** | functional + negative |
| **Ưu tiên (priority)** | P2 — Medium/Low (regression blind R3) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PRICE-COUPON-OPTIN · FB-BLIND-R3 (coupon tự áp, không rõ nguồn) · P2 |

- **Tiền điều kiện:** Tiếp nối PRICE-01 (giỏ VIP 600.000đ, quy trình chấp nhận WELCOME10).
- **Dữ liệu test cụ thể:** Lần 1 nhập `WELCOME10`; lần 2 nhập `SALE20` (mã không thuộc quy trình này); lần 3 xoá trống.
- **Bước thực hiện:**
1. Nhập WELCOME10, chạy thử; đọc dòng coupon + tổng.
2. Đổi thành SALE20, chạy thử; đọc dòng coupon + tổng.
3. Xoá trống ô Coupon, chạy thử lại.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Coupon áp đúng mức của mã (10% tạm tính, chạm mức tối đa thì ghi rõ "giảm tối đa … nên chỉ giảm …"); nhãn "Coupon WELCOME10 (bạn đã nhập)".
2. SALE20 không áp (0đ), lý do nêu quy trình chỉ chấp nhận WELCOME10 và cách sửa (nhập đúng mã hoặc để trống); tổng quay về mức không coupon.
3. Trống = không áp như PRICE-01, không "nhớ" mã cũ.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả 3 lần đúng số tiền coupon VÀ nhãn/lý do đúng như kỳ vọng. FAIL: mã sai vẫn giảm, mã đúng không giảm, thiếu nhãn nguồn gốc, hoặc xoá trống vẫn còn giảm. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Xoá trống ô Coupon sau case.

#### PRICE-03 — "Vì sao ra số này?" đủ mọi dòng tiền, giảm chồng nhau cộng khớp tổng giảm

| Trường | Giá trị |
|---|---|
| **ID** | PRICE-03 |
| **Tiêu đề** | "Vì sao ra số này?" đủ mọi dòng tiền, giảm chồng nhau cộng khớp tổng giảm |
| **Role / Persona** | TECH — Khó tính/kỹ thuật (SHOP đọc hiểu được là điều kiện kèm) |
| **Module / Chức năng** | Tính giá / Giải trình giá |
| **Loại test** | functional |
| **Ưu tiên (priority)** | P2 — Medium/Low (regression blind R3) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PRICE-EXPLAIN · FB-BLIND-R3 (thiếu dòng giảm 30.000đ, tổng giảm không khớp) · P2 |

- **Tiền điều kiện:** Phiên dùng thử; quy trình tính giá mẫu; khách VIP gắn bó ≥5 năm.
- **Dữ liệu test cụ thể:** Tạm tính 600.000đ; nhập coupon WELCOME10; khu vực giao có phí hoặc miễn phí đều được nhưng phải ghi rõ.
- **Bước thực hiện:**
1. Chạy thử, mở phần "Vì sao ra số này?".
2. Cộng tay từng dòng giảm (hạng, bảng quyết định, thân thiết, mùa vụ, đơn đầu, giảm tuỳ chỉnh, coupon) so với dòng Tổng giảm giá.
3. Kiểm tra: tạm tính − tổng giảm + vận chuyển + thuế = tổng cộng; tìm dòng giảm thân thiết.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Đủ dòng: tạm tính, từng khoản giảm kèm % × tạm tính = số tiền, tổng giảm, tiền hàng sau giảm, vận chuyển, thuế, tổng cộng.
2. Tổng các dòng giảm khớp đúng Tổng giảm giá, chênh lệch 0đ (chạm giới hạn giảm tối đa của shop thì có dòng giới hạn giải thích phần không giảm thêm).
3. Phép tính khớp 0đ; dòng giảm thân thiết hiện rõ số tiền (vd 5% × 600.000đ = 30.000đ), không bị gộp mất.
- **Tiêu chí PASS/FAIL (đo được):** PASS: đủ dòng VÀ cả hai phép cộng khớp 0đ VÀ mỗi dòng giảm có %/cơ sở tính. FAIL: thiếu bất kỳ dòng tiền nào, lệch ≥1đ không giải thích, hoặc chỉ ghi % không ghi số tiền. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Ghi lại bảng dòng tiền vào báo cáo làm bằng chứng đối chiếu.

#### PRICE-04 — Quy tắc không áp dụng hiện kèm lý do có số (400.000đ < 500.000đ) và thuế 8% rõ cơ sở tính

| Trường | Giá trị |
|---|---|
| **ID** | PRICE-04 |
| **Tiêu đề** | Quy tắc không áp dụng hiện kèm lý do có số và thuế 8% rõ cơ sở tính |
| **Role / Persona** | SHOP — Chủ shop thời trang, không biết code |
| **Module / Chức năng** | Tính giá / Giải trình giá + Thuế |
| **Loại test** | functional + boundary |
| **Ưu tiên (priority)** | P2 — Medium/Low (regression blind R3) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PRICE-EXPLAIN + REQ-PRICE-TAX-REVIEW · FB-BLIND-R3 (không thấy vì sao không giảm; thuế 8% không giải thích) · P2 |

- **Tiền điều kiện:** Quy trình có bước giảm 10% cho đơn từ 500.000đ; khách thường (không giảm hạng/thân thiết); ô Coupon trống.
- **Dữ liệu test cụ thể:** Tạm tính đúng 400.000đ; quốc gia VN (thuế 8%).
- **Bước thực hiện:**
1. Chạy thử với tạm tính 400.000đ.
2. Đọc mục "Quy tắc không áp dụng cho đơn này".
3. Đọc dòng Thuế và dòng Vận chuyển trong "Vì sao ra số này?".
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. Không giảm 10% (0đ cho bước đó); tổng tính trên 400.000đ.
2. Lý do có đủ hai số: "tạm tính 400.000đ nhỏ hơn ngưỡng 500.000đ"; coupon/hạng/thân thiết không áp cũng có lý do riêng, không im lặng.
3. Thuế ghi "8% theo quốc gia VN, tính trên tiền hàng sau giảm 400.000đ = 32.000đ" (không tính trên phí vận chuyển); vận chuyển ghi phí/miễn phí kèm lý do khu vực/ngưỡng.
- **Tiêu chí PASS/FAIL (đo được):** PASS: lý do không-áp có cả 400.000đ và 500.000đ VÀ dòng thuế có 8% + cơ sở tính + 32.000đ VÀ dòng vận chuyển có lý do. FAIL: chỉ ghi "chưa đủ điều kiện" không số, thuế chỉ ghi số tiền không %/cơ sở, hoặc thiếu dòng vận chuyển. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Khôi phục bước giảm về cấu hình mẫu nếu đã sửa.

#### PRICE-05 — Duyệt tay từ 500.000đ được giải thích cả khi chạm và khi chưa chạm ngưỡng

| Trường | Giá trị |
|---|---|
| **ID** | PRICE-05 |
| **Tiêu đề** | Duyệt tay từ 500.000đ được giải thích cả khi chạm và khi chưa chạm ngưỡng |
| **Role / Persona** | OPS — Vận hành SME, không rành API |
| **Module / Chức năng** | Tính giá / Duyệt đơn |
| **Loại test** | functional + boundary |
| **Ưu tiên (priority)** | P2 — Medium/Low (regression blind R3) |
| **Severity** | major (trọng số 3 điểm) |
| **Truy vết** | REQ-PRICE-TAX-REVIEW · FB-BLIND-R3 (duyệt tay ≥500.000đ không giải thích trong kết quả) · P2 |

- **Tiền điều kiện:** Shop ngưỡng duyệt tay 500.000đ; khách thường, điểm rủi ro thấp; ô Coupon trống.
- **Dữ liệu test cụ thể:** Đơn A tổng sau thuế/phí ≥500.000đ (vd tạm tính 600.000đ); đơn B tổng <500.000đ (vd tạm tính 400.000đ, thuế 8%).
- **Bước thực hiện:**
1. Chạy đơn A, đọc quyết định + dòng giải thích quyết định.
2. Chạy đơn B, đọc quyết định + dòng giải thích quyết định.
- **Kết quả kỳ vọng (theo từng bước, bước cuối là kết quả cuối):**
1. "Cần duyệt tay" kèm lý do có số: tổng đạt/vượt ngưỡng duyệt tay 500.000đ của shop; ghi rõ đây không phải từ chối.
2. "Duyệt tự động/không cần duyệt tay" kèm lý do có số: tổng dưới ngưỡng 500.000đ và điểm rủi ro dưới ngưỡng.
- **Tiêu chí PASS/FAIL (đo được):** PASS: cả hai đơn đúng quyết định VÀ giải thích nêu đúng ngưỡng 500.000đ + tổng thực tế. FAIL: chỉ hiện nhãn duyệt tay/duyệt tự động không lý do, sai ngưỡng, hoặc nói như bị từ chối. Thiếu bất kỳ ý nào trong tiêu chí PASS = FAIL; tính năng chưa có = FAIL (ghi "chưa có"), không loại khỏi mẫu số.
- **Hậu điều kiện / Dọn dữ liệu:** Không lưu đơn test vào dữ liệu dùng chung.


## 8. Mẫu báo cáo kết quả vòng test

### 8.1 Thông tin vòng test

| Trường | Giá trị |
|---|---|
| Phiên bản bộ test | 2.6 |
| Vòng blind | R__ (người test không xem kết quả vòng trước: Có/Không) |
| Build/môi trường demo | URL, thời điểm deploy/build, /health |
| Thời gian chạy | Bắt đầu — kết thúc (giờ Việt Nam) |
| Người test / Người quan sát | Mã người test theo role (không ghi thông tin cá nhân thừa) |
| Thiết bị/trình duyệt | Desktop ____px, trình duyệt + phiên bản |
| Điều kiện đầu | Seed mới/phiên dùng thử mới: Có/Không; sai lệch so với chuẩn: ____ |

### 8.2 Bảng kết quả từng case

| Case | Role | Severity | Priority | Loại | PASS/FAIL/Blocked | Điểm | Thời gian | Lần kẹt >30s | Bằng chứng | Ghi chú (ý thiếu / nguyên văn phàn nàn) |
|---|---|---|---|---|---|---:|---:|---:|---|---|
| SHOP-01 | SHOP | blocker | P0 | usability |  | /5 |  |  |  |  |
| … | … | … | … | … |  |  |  |  |  |  |

### 8.3 Tổng kết điểm và cổng blocker

| Tổng kết vòng | SHOP | TECH | OPS | BUY | Tổng |
|---|---:|---:|---:|---:|---:|
| Điểm đạt / tối đa | /__ | /__ | /__ | /__ | — |
| Điểm role /100 |  |  |  |  |  |
| Blocker FAIL (cổng) |  |  |  |  | ĐẠT / KHÔNG ĐẠT |
| FAIL "chưa có tính năng" |  |  |  |  |  |
| FAIL "có nhưng hỏng/khó dùng" |  |  |  |  |  |
| Blocked (lý do) |  |  |  |  |  |
| Thời gian trung vị/case |  |  |  |  |  |
| Tổng lần kẹt >30s |  |  |  |  |  |

**Kết luận vòng:** sẵn sàng / chưa sẵn sàng cho người dùng thật — lý do (blocker nào còn FAIL,
role nào dưới ngưỡng). **So với vòng trước:** điểm từng role tăng/giảm bao nhiêu trên tập
case chung; case nào đổi FAIL→PASS (retest) và PASS→FAIL (regression).

### 8.4 Mẫu báo cáo lỗi (một lỗi một phiếu)

| Trường | Nội dung |
|---|---|
| ID lỗi / Case liên quan | BUG-____ / ____-__ |
| Tiêu đề | [Module] Hành vi sai ngắn gọn, quan sát được |
| Severity / Priority | blocker/major/minor · P0/P1/P2 (nếu lệch nhau, giải thích) |
| Môi trường | Build, trình duyệt, tài khoản/tenant test (không ghi mật khẩu/token/secret) |
| Tiền điều kiện + Dữ liệu test | Như case gốc, ghi sai lệch nếu có |
| Bước tái hiện | Đánh số, tối thiểu để tái hiện |
| Kết quả thực tế | Kèm bằng chứng: ảnh, HTTP status, file, nguyên văn thông báo |
| Kết quả kỳ vọng | Trích tiêu chí PASS của case |
| Ảnh hưởng | Role nào bị chặn/mất niềm tin, tần suất gặp |
| Truy vết | REQ-* · FB-BLIND-R1/R2 · case regression cần chạy lại |
| Trạng thái | Mới / Đang sửa / Chờ retest / Đóng (retest PASS ngày __, build __) |

## 9. Quản lý thay đổi bộ test

- ID case không đổi, không tái sử dụng cho nội dung khác. Case bỏ đi thì đánh dấu
  "Loại bỏ từ phiên bản X, lý do…" và giữ trong tài liệu một phiên bản.
- Thêm/sửa case, đổi trọng số hoặc dữ liệu test → tăng phiên bản bộ test, ghi vào bảng dưới,
  và khi so điểm giữa các vòng phải tính lại trên tập case chung.
- Sau mỗi vòng blind: cập nhật ma trận truy vết bằng mã phiên blind gốc, bổ sung case cho
  lỗi mới phát hiện (regression) thay vì chỉ sửa lỗi rồi quên.

| Phiên bản | Thay đổi |
|---|---|
| 1.0 | 48 case, 4 role; mục tiêu/bước/kết quả kỳ vọng/PASS-FAIL/mức độ/loại; bảng chấm điểm trọng số 5/3/1 + cổng blocker. |
| 2.0 | Chuẩn hoá ISTQB: mỗi case đủ ID/role/module/loại/priority+severity/tiền điều kiện/dữ liệu cụ thể/bước đánh số/kỳ vọng từng bước/PASS-FAIL đo được/hậu điều kiện/truy vết; thêm thuật ngữ, kịch bản role theo hành trình + điểm dừng, ma trận truy vết REQ/feedback blind R1/R2/P0/P1, mẫu báo cáo kết quả + báo cáo lỗi, entry/exit criteria. Giữ nguyên 48 case và độ phủ chức năng/biên/bảo mật/niềm tin của 1.0. |
| 2.1 | Regression blind vòng 3 (nhóm kết nối): OPS-01 mở rộng hướng dẫn Gmail app password từng bước có link (bật xác minh 2 bước → tạo app password → dán vào, chặn dán nhầm mật khẩu thường); OPS-02 thêm hướng dẫn dán webhook URL vào hệ bán hàng khác (ai dán/dán ở đâu, Haravan/Sapo dạng chung, giới hạn Shopee trung thực); thêm OPS-13 (Zalo refresh token + tự gia hạn, Telegram trong dropdown kênh, một nơi lưu khoá duy nhất) → 49 case, OPS tối đa 37 điểm. So điểm với vòng trước trên tập 48 case chung. |
| 2.2 | Thêm 3 case regression blind R3 (SHOP-13 tiêu đề PDF dài + preview trong khung nhìn; OPS-14 nhập đơn hàng Excel/CSV lỗi từng dòng + dedupe mã đơn; TECH-13 giới hạn 2MB/1.000 dòng + cách ly tenant + formula injection khi nhập đơn). Tổng 52 case; so điểm vòng trước tính trên tập chung. (Tích hợp P2: case nhập đơn đổi ID OPS-13 → OPS-14 vì OPS-13 đã dùng cho Zalo/Telegram ở 2.1.) |
| 2.3 | Thêm 5 case regression blind R3 pricing minh bạch (PRICE-01 coupon trống không tự áp; PRICE-02 nhập coupon mới áp + sai mã báo rõ; PRICE-03 "Vì sao ra số này?" đủ dòng tiền, giảm chồng nhau cộng khớp; PRICE-04 quy tắc không áp kèm lý do 400.000đ < 500.000đ + thuế 8% rõ cơ sở; PRICE-05 duyệt tay ≥500.000đ giải thích cả hai phía ngưỡng). Báo riêng ngoài tập case chung khi so điểm. |
| 2.4 | Thêm 10 case regression blind R3 nhóm đồng bộ trạng thái (SYNC-01..10: điều hướng trực tiếp trang Gói, header đổi gói, route /nang-cao, tìm kiếm nhật ký, audit hành động chính/quota, gating Pro khớp bảng giá, xác nhận đăng xuất dùng thử, presence/dropdown stale, nhãn giờ Việt Nam, nhất quán sau hạ gói). Tính điểm regression riêng, không đổi mẫu số tập chung. | Tổng 67 case.
| 2.5 | Thêm 8 case regression P3 nhánh A (TRUST-01..08: route /nang-cao, audit khoá API/nâng-hạ gói/quota, chống bấm đúp, mẫu không ăn quota + cảnh báo sắp hết, xác nhận hạ gói, gating Free + khoá cũ tạm ngưng, hết flash mời đăng nhập, phạm vi tìm log). Tính điểm regression riêng. | Tổng 75 case.
| 2.6 | Thêm 5 case regression P3 nhánh B (PROMO-01..05: wizard khuyến mãi chạy thử 600.000đ/400.000đ, cảnh báo giảm chồng từng khoản, giảm cố định/khách thường, coupon opt-in, seed thời trang sạch không QA/XSS). Tính điểm regression riêng. | Tổng 80 case.

## 10. Regression blind vòng 3 — đồng bộ trạng thái (SYNC)

Mười case dưới đây khoá lại đúng các lỗi blind vòng 3 của nhóm "đồng bộ trạng
thái": mọi nơi hiển thị trạng thái (trang Gói, header, sidebar, presence,
dropdown, nhật ký) phải khớp nguồn sự thật phía máy chủ tại thời điểm xem,
không kẹt trạng thái cũ. Chạy kèm tập case chung khi so điểm giữa các vòng;
case SYNC tính điểm riêng như regression (severity major = 3 điểm, minor = 1).

### SYNC-01 — Điều hướng trực tiếp tới Gói & thanh toán khi đã đăng nhập

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-01 / SHOP / Gói & thanh toán |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | FB-BLIND-R3 (trang Gói báo "Đăng nhập để xem gói" khi đã đăng nhập) |

- **Tiền điều kiện:** Đã đăng nhập (tài khoản demo hoặc dùng thử) ở một tab.
- **Dữ liệu test:** URL trực tiếp `/goi-thanh-toan` mở ở tab mới (sessionStorage trống, cookie còn).
- **Bước thực hiện:** 1. Mở tab mới, dán URL `/goi-thanh-toan`. 2. Chờ trang tải xong. 3. Đọc gói hiện tại + mức đã dùng.
- **Kết quả kỳ vọng:** 1. Không bị đẩy về đăng nhập. 2. Trang hiện gói thật của shop, không hiện "Đăng nhập để xem gói". 3. Số đã dùng/hạn mức khớp `/api/billing/me`.
- **PASS/FAIL:** PASS khi cả 3 bước đúng và không cần bấm thêm nút nào. FAIL nếu hiện mời đăng nhập dù phiên còn hạn.
- **Hậu điều kiện:** Không đổi dữ liệu.

### SYNC-02 — Header đổi gói ngay sau nâng cấp Pro giả lập

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-02 / BUY / Gói & thanh toán + header shell |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | FB-BLIND-R3 (header vẫn "Miễn phí" sau nâng cấp Pro) |

- **Tiền điều kiện:** Shop ở gói Miễn phí, đăng nhập bằng quản trị shop.
- **Dữ liệu test:** Nâng cấp giả lập lên Pro.
- **Bước thực hiện:** 1. Vào Gói & thanh toán, bấm chuyển sang Pro, xác nhận. 2. Nhìn nhãn gói ở header (không tải lại trang). 3. Tải lại trang, nhìn lại header + trang Gói.
- **Kết quả kỳ vọng:** 1. Trang Gói báo gói hiện tại là Pro + hoá đơn giả lập mới. 2. Header hiện "Gói Pro" ngay. 3. Sau tải lại vẫn Pro ở cả hai nơi.
- **PASS/FAIL:** PASS khi header đổi trong ≤2 giây không cần reload và bền sau reload. FAIL nếu bất kỳ nơi nào còn "Miễn phí".
- **Hậu điều kiện:** Hạ về Miễn phí nếu cần khôi phục seed.

### SYNC-03 — Route /nang-cao hiện đúng trang Ruleset động & phân quyền

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-03 / TECH / Điều hướng shell |
| **Loại / Priority / Severity** | functional / P2 / major |
| **Truy vết** | FB-BLIND-R3 (/app/nang-cao hiện sai trang Người dùng & shop) |

- **Tiền điều kiện:** Đã đăng nhập.
- **Dữ liệu test:** URL `/nang-cao` và mục menu "Ruleset động & phân quyền".
- **Bước thực hiện:** 1. Mở trực tiếp `/nang-cao`. 2. Kiểm tra tiêu đề trang + mục sidebar đang sáng. 3. Bấm sang "Người dùng & shop" rồi quay lại bằng menu Nâng cao.
- **Kết quả kỳ vọng:** 1. Trang ruleset động & phân quyền (không phải danh sách người dùng). 2. Sidebar sáng đúng mục Nâng cao/Ruleset. 3. Hai trang phân biệt rõ, URL khớp trang.
- **PASS/FAIL:** PASS khi cả 3 đúng. FAIL nếu /nang-cao hiện trang người dùng hoặc highlight sai.
- **Hậu điều kiện:** Không đổi dữ liệu.

### SYNC-04 — Tìm kiếm nhật ký hệ thống lọc thật

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-04 / OPS / Nhật ký hệ thống |
| **Loại / Priority / Severity** | functional / P2 / major |
| **Truy vết** | FB-BLIND-R3 (tìm kiếm nhật ký bị bỏ qua) |

- **Tiền điều kiện:** Đã chạy thử tính giá ít nhất một lần để có log Pricing.
- **Dữ liệu test:** Từ khoá `Pricing`, `Error`, một chuỗi không tồn tại `khong-ton-tai-xyz`.
- **Bước thực hiện:** 1. Vào Nhật ký hệ thống, gõ `Pricing`. 2. Xoá, gõ `Error`. 3. Gõ chuỗi không tồn tại. 4. Bật tự làm mới rồi gõ lại `Pricing`.
- **Kết quả kỳ vọng:** 1. Chỉ còn dòng khớp + dòng chữ "Đang lọc theo… N dòng khớp". 2. Chỉ còn dòng mức Error (hoặc 0 dòng kèm giải thích). 3. Thông báo không có dòng khớp, gợi ý từ khoá khác. 4. Kết quả lọc không bị bản tự làm mới ghi đè.
- **PASS/FAIL:** PASS khi cả 4 đúng. FAIL nếu danh sách không đổi khi gõ hoặc kết quả cũ nhảy lại.
- **Hậu điều kiện:** Xoá ô tìm kiếm, tắt tự làm mới.

### SYNC-05 — Nhật ký kiểm toán ghi hành động chính và lần bị chặn

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-05 / BUY / Nhật ký kiểm toán |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | FB-BLIND-R3 (audit thiếu chạy thử pricing, xuất bản, chặn quota) |

- **Tiền điều kiện:** Đăng nhập quản trị shop; shop Miễn phí đã có đủ 5 quy trình (hoặc tạo thêm tới hạn mức).
- **Dữ liệu test:** Một lần chạy thử tính giá, một lần xuất bản, một lần tạo quy trình vượt hạn mức.
- **Bước thực hiện:** 1. Chạy thử tính giá ở tab Quy trình. 2. Xuất bản một quy trình. 3. Tạo quy trình mới vượt hạn mức Free. 4. Mở Nhật ký hệ thống → Nhật ký kiểm toán, tìm lần lượt `xuất bản`, `quota`.
- **Kết quả kỳ vọng:** 1–3. Thao tác thành công/bị chặn kèm thông báo tiếng Việt. 4. Audit có đủ 3 dòng: Chạy thử tính giá, Xuất bản quy trình, Bị chặn hạn mức (quota) kèm người làm + thời gian giờ Việt Nam; tìm kiếm lọc đúng.
- **PASS/FAIL:** PASS khi đủ 3 dòng và tìm kiếm đúng. FAIL nếu thiếu bất kỳ hành động nào.
- **Hậu điều kiện:** Xoá quy trình test nếu đã tạo.

### SYNC-06 — Gói Miễn phí không tạo được khoá API/phòng ban/khoá kết nối (gating khớp bảng giá)

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-06 / BUY / Gói & tính năng Pro |
| **Loại / Priority / Severity** | security/functional / P1 / major |
| **Truy vết** | FB-BLIND-R3 (Free tạo được API key/phòng ban trong khi bảng giá ghi Pro) |

- **Tiền điều kiện:** Shop ở gói Miễn phí, đăng nhập quản trị shop; bảng giá ghi khoá kết nối + phòng ban thuộc Pro.
- **Dữ liệu test:** Tạo khoá API, thêm phòng ban "Kinh doanh", lưu khoá Slack.
- **Bước thực hiện:** 1. Vào Kết nối & khoá, thử tạo khoá API. 2. Thử thêm phòng ban. 3. Thử lưu khoá kết nối. 4. Nâng cấp Pro giả lập rồi làm lại cả ba.
- **Kết quả kỳ vọng:** 1–3. Bị chặn 403 với thông báo tiếng Việt nêu rõ tính năng thuộc gói Pro + lối nâng cấp; không tạo được dữ liệu. 4. Cả ba tạo được; khoá API đầy đủ chỉ hiện một lần, danh sách chỉ hiện phần nhận diện.
- **PASS/FAIL:** PASS khi Free bị chặn cả ba và Pro làm được cả ba. FAIL nếu Free tạo được bất kỳ mục nào hoặc thông báo không phải tiếng Việt rõ ràng.
- **Hậu điều kiện:** Thu hồi khoá test, xoá phòng ban test, hạ gói nếu cần.

### SYNC-07 — Đăng xuất phiên dùng thử có hộp xác nhận mất dữ liệu

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-07 / SHOP / Phiên dùng thử |
| **Loại / Priority / Severity** | usability / P1 / major |
| **Truy vết** | FB-BLIND-R3 (đăng xuất dùng thử mất dữ liệu không cảnh báo) |

- **Tiền điều kiện:** Đang ở phiên dùng thử, đã tạo ít nhất một quy trình.
- **Dữ liệu test:** Nút Đăng xuất ở header.
- **Bước thực hiện:** 1. Bấm Đăng xuất. 2. Bấm Huỷ ở hộp xác nhận. 3. Bấm Đăng xuất lần nữa và xác nhận.
- **Kết quả kỳ vọng:** 1. Hộp xác nhận cảnh báo rõ shop tạm + toàn bộ dữ liệu sẽ bị xoá, không khôi phục được. 2. Vẫn ở trong phiên, dữ liệu nguyên vẹn. 3. Đăng xuất thật, về trang công khai.
- **PASS/FAIL:** PASS khi cả 3 đúng. FAIL nếu đăng xuất ngay không cảnh báo hoặc Huỷ vẫn mất phiên.
- **Hậu điều kiện:** Phiên dùng thử đã kết thúc theo thiết kế.

### SYNC-08 — Presence và dropdown không giữ trạng thái cũ (stale)

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-08 / OPS / Shell + Quy trình |
| **Loại / Priority / Severity** | functional / P2 / minor |
| **Truy vết** | FB-BLIND-R3 (presence/dropdown stale) |

- **Tiền điều kiện:** Đã đăng nhập, có một quy trình đã lưu đang mở.
- **Dữ liệu test:** Đổi tên quy trình đang mở; xoá quy trình đang mở; đăng xuất rồi đăng nhập tài khoản khác.
- **Bước thực hiện:** 1. Đổi tên quy trình đang mở, nhìn dòng "Đang sửa quy trình" + dropdown "Đã lưu". 2. Xoá quy trình đang mở. 3. Đăng xuất, đăng nhập lại, nhìn dropdown tenant/nhãn gói.
- **Kết quả kỳ vọng:** 1. Presence + dropdown hiện tên mới ngay. 2. Presence biến mất, dropdown không còn tên đã xoá. 3. Không còn tenant/gói của phiên cũ.
- **PASS/FAIL:** PASS khi cả 3 đúng không cần tải lại trang. FAIL nếu bất kỳ nơi nào còn tên/gói cũ.
- **Hậu điều kiện:** Tạo lại quy trình mẫu nếu cần.

### SYNC-09 — Nhãn múi giờ nhật ký đúng giờ Việt Nam

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-09 / OPS / Nhật ký hệ thống |
| **Loại / Priority / Severity** | functional / P2 / minor |
| **Truy vết** | FB-BLIND-R3 (giờ UTC ghi nhãn giờ VN) |

- **Tiền điều kiện:** Biết giờ Việt Nam hiện tại; trình duyệt có thể đặt múi giờ khác.
- **Dữ liệu test:** Một hành động vừa làm (chạy thử tính giá) để có dòng log/audit mới nhất.
- **Bước thực hiện:** 1. Ghi giờ Việt Nam hiện tại. 2. Chạy thử tính giá. 3. Mở Nhật ký hệ thống, đọc giờ dòng mới nhất ở cả log hệ thống và kiểm toán.
- **Kết quả kỳ vọng:** 3. Giờ hiển thị khớp giờ Việt Nam (±1 phút), cột ghi rõ "giờ Việt Nam"; không lệch 7 giờ như giờ UTC.
- **PASS/FAIL:** PASS khi lệch ≤1 phút. FAIL nếu lệch khoảng 7 giờ hoặc nhãn múi giờ sai/thiếu.
- **Hậu điều kiện:** Không đổi dữ liệu.

### SYNC-10 — Trạng thái gói nhất quán giữa các trang sau khi hạ gói

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | SYNC-10 / BUY / Gói & gating |
| **Loại / Priority / Severity** | functional / P2 / major |
| **Truy vết** | FB-BLIND-R3 (đồng bộ trạng thái gói) |

- **Tiền điều kiện:** Shop đang Pro, đã có khoá API/phòng ban.
- **Dữ liệu test:** Hạ về Miễn phí (giả lập).
- **Bước thực hiện:** 1. Hạ gói ở trang Gói & thanh toán. 2. Nhìn header + trang Gói. 3. Vào Kết nối & khoá, thử tạo thêm khoá API. 4. Xem nhật ký kiểm toán.
- **Kết quả kỳ vọng:** 1–2. Mọi nơi hiện Miễn phí ngay. 3. Bị chặn tính năng Pro như SYNC-06; khoá/phòng ban cũ vẫn xem được, không bị xoá lặng lẽ. 4. Audit có dòng Đổi gói + Bị chặn tính năng gói Pro.
- **PASS/FAIL:** PASS khi cả 4 đúng. FAIL nếu nơi nào còn Pro, dữ liệu cũ biến mất, hoặc tạo mới vẫn được.
- **Hậu điều kiện:** Nâng lại Pro nếu seed cần.

## 11. Regression P3 nhánh A — niềm tin người khó tính (TRUST)

Tám case dưới đây khoá lại các lỗi thật vòng P3 nhánh A: route nâng cao,
audit đầy đủ, chống bấm đúp, mẫu không ăn quota, xác nhận hạ gói, gating
Free + chính sách khoá cũ tạm ngưng, hết flash mời đăng nhập, phạm vi tìm
log. Tính điểm regression riêng như SYNC (major = 3, minor = 1). Test tự
động tương ứng: `P3TrustTests` (audit/idempotency/gating/quota) và
`StateSyncTests.LogSearch_MatchesOnlyDisplayedFields`.

### TRUST-01 — /app/nang-cao hiện đúng trang Ruleset động & phân quyền

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-01 / TECH / Điều hướng shell |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | P3-A1 (/nang-cao render Tổng quan vì island thiếu tab advanced) |

- **Tiền điều kiện:** Đã đăng nhập quản trị shop.
- **Dữ liệu test:** URL trực tiếp `/app/nang-cao`; mục sidebar "Ruleset động & phân quyền".
- **Bước thực hiện:** 1. Mở trực tiếp URL ở tab mới. 2. Đọc tiêu đề + nội dung. 3. Sang Tổng quan rồi bấm mục sidebar quay lại.
- **Kết quả kỳ vọng:** 1–2. Trang Ruleset động & phân quyền (bộ quy tắc đã xuất bản, đối chiếu phân quyền), không phải Tổng quan, không phải Người dùng & shop. 3. Sidebar sáng đúng mục, URL khớp trang.
- **PASS/FAIL:** PASS khi cả hai đường vào đều đúng trang. FAIL nếu bất kỳ đường nào hiện Tổng quan.
- **Hậu điều kiện:** Không đổi dữ liệu.

### TRUST-02 — Audit ghi đủ: khoá API, nâng/hạ gói, chặn quota

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-02 / BUY / Nhật ký kiểm toán |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | P3-A2 (audit thiếu hành động chính/lần bị chặn) |

- **Tiền điều kiện:** Shop Pro, đăng nhập quản trị shop.
- **Dữ liệu test:** Tạo + thu hồi một khoá API; nâng Pro→Enterprise rồi hạ về Miễn phí; một thao tác vượt hạn mức (nhân bản quy trình khi đã đủ 5 ở Free, hoặc tạo người dùng vượt 3).
- **Bước thực hiện:** 1. Làm lần lượt các thao tác trên. 2. Mở Nhật ký quản trị, tìm "khoá API", "gói", "quota".
- **Kết quả kỳ vọng:** Audit có đủ: Tạo khoá API, Thu hồi khoá API, Nâng gói, Hạ gói (ghi rõ chiều, không chỉ "Đổi gói"), Bị chặn hạn mức (quota) — kèm người làm + thời gian; nhãn tiếng Việt, không mã thô.
- **PASS/FAIL:** PASS khi đủ 5 loại dòng. FAIL nếu thiếu bất kỳ loại nào hoặc nhãn là mã kỹ thuật.
- **Hậu điều kiện:** Nâng lại gói cần cho seed nếu cần.

### TRUST-03 — Bấm đúp tạo khoá API không tạo hai khoá

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-03 / TECH / Kết nối & khoá |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | P3-A3 (bấm đúp tạo trùng khoá) |

- **Tiền điều kiện:** Shop Pro, ở mục Kết nối & khoá.
- **Dữ liệu test:** Tên khoá "Khoá bấm đúp"; bấm Tạo hai lần thật nhanh (hoặc gửi lại cùng yêu cầu).
- **Bước thực hiện:** 1. Nhập tên, bấm đúp nút Tạo khoá API. 2. Đếm khoá trong danh sách. 3. Kiểm tra audit.
- **Kết quả kỳ vọng:** Nút khoá + hiện "Đang tạo khoá…" ngay lần bấm đầu; chỉ đúng một khoá được tạo; audit chỉ một dòng Tạo khoá API; khoá đầy đủ hiện một lần.
- **PASS/FAIL:** PASS khi đúng một khoá + một dòng audit. FAIL nếu hai khoá trùng tên xuất hiện.
- **Hậu điều kiện:** Thu hồi khoá test.

### TRUST-04 — Mở mẫu quy trình không ăn quota; cảnh báo trước khi tạo mới sắp hết

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-04 / SHOP / Quy trình + hạn mức |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | P3-A4 (mở mẫu tự lưu ăn quota) |

- **Tiền điều kiện:** Shop Free đã dùng 4/5 quy trình.
- **Dữ liệu test:** Mẫu Tính giá; nút Lưu nháp.
- **Bước thực hiện:** 1. Ghi số quy trình đã dùng ở trang Gói. 2. Mở mẫu Tính giá, sửa nhẹ, KHÔNG bấm lưu; quay lại trang Gói đếm lại. 3. Vào Quy trình bấm Lưu nháp.
- **Kết quả kỳ vọng:** 2. Số đã dùng không đổi; trên canvas có ghi chú mẫu chưa lưu/chưa tính hạn mức. 3. Trước khi lưu hiện cảnh báo sắp hết hạn mức (4/5, suất cuối cùng) để xác nhận/huỷ.
- **PASS/FAIL:** PASS khi mở mẫu không đổi số đã dùng và lưu mới có cảnh báo. FAIL nếu mở mẫu đã tăng số đã dùng.
- **Hậu điều kiện:** Xoá quy trình test nếu đã lưu.

### TRUST-05 — Hạ gói có hộp xác nhận nêu mất tính năng gì

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-05 / BUY / Gói & thanh toán |
| **Loại / Priority / Severity** | usability / P1 / major |
| **Truy vết** | P3-A5 (hạ gói lặng lẽ) |

- **Tiền điều kiện:** Shop Pro (đang dùng trên hạn mức Free nếu được).
- **Dữ liệu test:** Nút "Chuyển về gói Miễn phí".
- **Bước thực hiện:** 1. Bấm chuyển về Miễn phí. 2. Đọc hộp xác nhận, bấm "Giữ gói hiện tại". 3. Bấm lại và xác nhận hạ.
- **Kết quả kỳ vọng:** 1. Hộp xác nhận trong trang liệt kê tính năng mất (khoá kết nối, phòng ban…), hạn mức thu hẹp kèm số đang dùng, chính sách khoá cũ tạm ngưng. 2. Gói vẫn Pro. 3. Hạ thật, mọi nơi hiện Miễn phí.
- **PASS/FAIL:** PASS khi huỷ giữ nguyên gói và hộp nêu đủ mất mát. FAIL nếu hạ ngay không xác nhận.
- **Hậu điều kiện:** Nâng lại Pro nếu seed cần.

### TRUST-06 — Free khoá form Pro; khoá cũ tạm ngưng nhất quán

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-06 / BUY / Kết nối & khoá + gating |
| **Loại / Priority / Severity** | security/functional / P1 / major |
| **Truy vết** | P3-A6 (form Pro vẫn mở ở Free; banner mâu thuẫn danh sách) |

- **Tiền điều kiện:** Shop Pro đã có 1 khoá API + 1 khoá kết nối + 1 phòng ban; hạ về Miễn phí.
- **Dữ liệu test:** Mục Kết nối & khoá sau khi hạ gói.
- **Bước thực hiện:** 1. Mở Kết nối & khoá, đọc banner + danh sách + thẻ kênh. 2. Tìm form tạo khoá API/phòng ban/khoá kết nối. 3. Thử kiểm tra/gửi thử khoá kết nối cũ; thu hồi khoá API cũ; xoá phòng ban cũ. 4. Chạy quy trình có bước Gửi thông báo qua kênh có khoá cũ.
- **Kết quả kỳ vọng:** 1. Banner, danh sách và thẻ kênh cùng nói khoá cũ "Tạm ngưng (gói Miễn phí)", không nơi nào ghi "Đang dùng/đã kết nối". 2. Không còn form tạo mới, có giải thích + nút nâng cấp. 3. Kiểm tra/gửi thử bị khoá hoặc chặn tiếng Việt; thu hồi/xoá vẫn được. 4. Runtime không dùng khoá đã tạm ngưng: thông báo chỉ ghi hộp thư đi, kết quả nói rõ "khoá tạm ngưng do gói Miễn phí, chưa gửi thật".
- **PASS/FAIL:** PASS khi cả bốn đúng. FAIL nếu form tạo mới còn bấm được, trạng thái mâu thuẫn, hoặc quy trình vẫn gửi thật bằng khoá cũ khi đang Free.
- **Hậu điều kiện:** Nâng lại Pro nếu seed cần.

### TRUST-07 — Không flash "Đăng nhập để xem…" khi đã đăng nhập

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-07 / SHOP / Phiên đăng nhập |
| **Loại / Priority / Severity** | usability / P2 / minor |
| **Truy vết** | P3-A7 (flash mời đăng nhập khi phiên còn hạn) |

- **Tiền điều kiện:** Đã đăng nhập; mạng có thể làm chậm (throttling) để quan sát.
- **Dữ liệu test:** Tải lại lần lượt Tổng quan, Gói & thanh toán, Kết nối & khoá, Quản trị.
- **Bước thực hiện:** 1. Tải lại từng trang, quan sát khung đầu tiên. 2. Chờ tải xong.
- **Kết quả kỳ vọng:** 1. Chỉ hiện "Đang tải…" (skeleton), không hiện "Đăng nhập để xem…". 2. Nội dung thật của shop hiện ra, không cần bấm thêm.
- **PASS/FAIL:** PASS khi không trang nào flash mời đăng nhập. FAIL nếu thấy thông điệp đó dù chỉ thoáng qua khi đã đăng nhập.
- **Hậu điều kiện:** Không đổi dữ liệu.

### TRUST-08 — Tìm log đúng phạm vi hiển thị, tìm được mã shop

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | TRUST-08 / OPS / Nhật ký hệ thống |
| **Loại / Priority / Severity** | functional / P2 / minor |
| **Truy vết** | P3-A8 (tìm log khớp trường ẩn, không tìm được mã shop) |

- **Tiền điều kiện:** Đã có log của shop; biết mã shop hiển thị trong dòng log.
- **Dữ liệu test:** Từ khoá: mã shop, `tenant`, tên property ẩn (vd `CorrelationId`), một mã truy vết hiển thị.
- **Bước thực hiện:** 1. Đọc dòng ghi phạm vi tìm dưới ô tìm kiếm. 2. Tìm mã shop. 3. Tìm `tenant` và `CorrelationId`. 4. Tìm mã truy vết.
- **Kết quả kỳ vọng:** 1. Phạm vi ghi rõ: nội dung/mức/nguồn/mã shop/mã truy vết/mã lượt chạy. 2. Ra đúng dòng của shop. 3. Không kéo về mọi dòng vì trường ẩn. 4. Ra dòng có mã truy vết đó.
- **PASS/FAIL:** PASS khi cả bốn đúng. FAIL nếu mã shop không tìm được hoặc từ khoá trường ẩn khớp hàng loạt.
- **Hậu điều kiện:** Xoá ô tìm kiếm.

## 12. Regression P3 nhánh B — wizard khuyến mãi + dữ liệu mẫu sạch (PROMO)

> Thêm ở vòng P3 (nhánh B): wizard "Tạo khuyến mãi" cho chủ shop không biết code
> và dọn seed guest/demo về một shop thời trang nhất quán. Truy vết gốc:
> SHOP-04 (giảm 10% đơn từ 500.000đ), SHOP-05 (giảm cố định), SHOP-06 (biên
> ngưỡng), PRICE-01..05 (coupon opt-in, giải thích đủ dòng tiền, giảm chồng).
> Lưu ý diễn giải SHOP-04: "giảm 60.000đ" là khoản của chính khuyến mãi;
> tổng khách trả còn gồm các khoản giảm chồng đang có (hạng khách, bảng
> quyết định, thân thiết) + thuế 8% + vận chuyển — wizard phải liệt kê đủ,
> không được hứa "còn 540.000đ" như tổng cuối khi khách mẫu là VIP.

### PROMO-01 — Tạo khuyến mãi giảm 10% đơn từ 500.000đ bằng wizard, chạy thử 600.000đ/400.000đ

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | PROMO-01 / SHOP / Wizard khuyến mãi |
| **Loại / Priority / Severity** | functional / P0 / blocker |
| **Truy vết** | SHOP-04 · SHOP-06 · REQ-WF-01/03 · P3-B |

- **Tiền điều kiện:** Đã vào workspace dùng thử (SHOP-03) hoặc chưa đăng nhập (chạy thử không cần đăng nhập); chưa được gợi ý thao tác.
- **Dữ liệu test:** Giảm 10%, đơn tối thiểu 500.000đ, không mã coupon, mọi hạng khách, khách mẫu VIP.
- **Bước thực hiện:** 1. Từ màn hình chính bấm "Tạo khuyến mãi" (thẻ lớn hoặc nút trong Quy trình). 2. Chọn giảm %, nhập 10 và đơn tối thiểu 500000. 3. Đọc kết quả chạy thử hai đơn mẫu. 4. Bấm "Xuất bản khuyến mãi". 5. Mở quy trình đã lưu trên canvas.
- **Kết quả kỳ vọng:** 1. Tìm thấy điểm vào trong ≤2 nhấp, nhãn tiếng Việt, không JSON/code. 2. Form chỉ hỏi mức giảm + đơn tối thiểu (+ tuỳ chọn mã/hạng). 3. Đơn 600.000đ: khuyến mãi giảm đúng 60.000đ; đơn 400.000đ: không giảm, lý do "chưa đạt đơn tối thiểu 500.000đ" bằng tiếng Việt. 4. Lưu thành công, có xác nhận + hướng dẫn dùng. 5. Canvas hiện quy trình 3 bước (Giỏ hàng → Khuyến mãi → Tổng kết), không phải flow mẫu 14 bước; chạy thử trên canvas cho cùng số tiền.
- **PASS/FAIL:** PASS khi đủ 5 ý và số tiền đúng. FAIL nếu phải sửa flow mẫu/kéo thả mới tạo được, kết quả sai, hoặc không có chạy thử hai đơn mẫu.
- **Hậu điều kiện:** Giữ khuyến mãi đã xuất bản cho PROMO-02/03; ghi tên + phiên bản vào báo cáo.

### PROMO-02 — Cảnh báo giảm chồng liệt kê từng khoản đang có

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | PROMO-02 / SHOP / Wizard khuyến mãi |
| **Loại / Priority / Severity** | functional / P0 / blocker |
| **Truy vết** | PRICE-03 · SHOP-04 · P3-B |

- **Tiền điều kiện:** PROMO-01, khách mẫu VIP (gắn bó 6 năm).
- **Dữ liệu test:** Như PROMO-01.
- **Bước thực hiện:** 1. Đọc hộp cảnh báo ở đơn mẫu 600.000đ. 2. Mở "Vì sao ra số này? Xem từng dòng tiền". 3. Đối chiếu tổng.
- **Kết quả kỳ vọng:** 1. Cảnh báo "giảm chồng" liệt kê từng khoản: giảm theo hạng VIP −90.000đ, bảng quyết định −30.000đ, giảm thân thiết −30.000đ (tổng chồng 150.000đ) ngoài 60.000đ của khuyến mãi. 2. Bảng dòng tiền đủ: tạm tính, từng khoản giảm, tổng giảm 210.000đ, tiền hàng sau giảm 390.000đ, vận chuyển, thuế 8% = 31.200đ, tổng cộng 421.200đ; kèm tổng nếu không có khuyến mãi (486.000đ). 3. Các dòng cộng khớp tổng, không khoản nào "mất tích".
- **PASS/FAIL:** PASS khi liệt kê đủ từng khoản chồng + số khớp. FAIL nếu chỉ cảnh báo chung chung, thiếu khoản, hoặc tổng không khớp.
- **Hậu điều kiện:** Không đổi dữ liệu.

### PROMO-03 — Giảm cố định và khách thường không bị cảnh báo chồng oan

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | PROMO-03 / SHOP / Wizard khuyến mãi |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | SHOP-05 · REQ-WF-02 · P3-B |

- **Tiền điều kiện:** Wizard đang mở.
- **Dữ liệu test:** Giảm cố định 50.000đ, đơn tối thiểu 0, khách mẫu Thường.
- **Bước thực hiện:** 1. Chọn "Giảm số tiền cố định", nhập 50000, đơn tối thiểu 0, khách mẫu Thường. 2. Đọc hai đơn mẫu.
- **Kết quả kỳ vọng:** Cả hai đơn 600.000đ và 400.000đ đều giảm đúng 50.000đ; tiền định dạng Việt (50.000đ); không hộp cảnh báo giảm chồng (khách thường không có ưu đãi nào khác); thuế/tổng vẫn giải thích đủ.
- **PASS/FAIL:** PASS khi đúng số + đúng định dạng + không cảnh báo oan. FAIL nếu giảm vượt đơn thành âm, định dạng "50000.00", hoặc cảnh báo chồng khi không có khoản chồng.
- **Hậu điều kiện:** Không lưu (đóng wizard) hoặc ghi rõ trạng thái để lại.

### PROMO-04 — Mã coupon tuỳ chọn: chỉ áp khi khách nhập mã, trống thì không áp

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | PROMO-04 / SHOP / Wizard khuyến mãi + coupon |
| **Loại / Priority / Severity** | functional / P0 / blocker |
| **Truy vết** | PRICE-01 · PRICE-02 · P3-B |

- **Tiền điều kiện:** Workspace dùng thử; wizard đang mở.
- **Dữ liệu test:** Giảm 10%, đơn tối thiểu 500.000đ, mã coupon tự chọn (vd KM10 + hậu tố riêng để không trùng), khách mẫu VIP.
- **Bước thực hiện:** 1. Nhập mã, đọc chạy thử. 2. Xuất bản. 3. Tính giá thử đơn 600.000đ khách thường có nhập mã. 4. Tính giá lại với ô mã để trống.
- **Kết quả kỳ vọng:** 1. Chạy thử ghi rõ khoản giảm chỉ khi khách nhập mã, để trống là không áp; đơn 400.000đ không áp vì chưa đạt tối thiểu. 2. Xuất bản thành công, mã hoạt động. 3. Coupon giảm 60.000đ, nhãn "bạn đã nhập". 4. Coupon không áp (trạng thái không áp + lý do), tổng cao hơn đúng phần coupon + thuế tương ứng; hệ thống không tự điền mã.
- **PASS/FAIL:** PASS khi cả 4 đúng. FAIL nếu mã tự áp khi trống, mã xuất bản không dùng được, hoặc chạy thử hứa giảm vô điều kiện.
- **Hậu điều kiện:** Ghi mã đã tạo; không dùng lại mã của phiên khác.

### PROMO-05 — Dữ liệu mẫu sạch: một shop thời trang, không QA/XSS, không công cụ test ở màn thường

| Trường | Giá trị |
|---|---|
| **ID / Role / Module** | PROMO-05 / SHOP / Dữ liệu mẫu + Dữ liệu của tôi |
| **Loại / Priority / Severity** | functional / P1 / major |
| **Truy vết** | SHOP-03 · P3-B (dọn seed guest) |

- **Tiền điều kiện:** Phiên dùng thử mới tinh (guest) và/hoặc shop demo chung.
- **Dữ liệu test:** Danh sách sản phẩm/khách mẫu mặc định.
- **Bước thực hiện:** 1. Vào Dữ liệu của tôi → Sản phẩm. 2. Xem khách hàng mẫu. 3. Quét màn hình chính + tab Dữ liệu tìm nút/công cụ kiểm thử.
- **Kết quả kỳ vọng:** 1. Chỉ sản phẩm thời trang nhất quán (Áo khoác dạ nữ 600.000đ, Váy mùa hè 180.000đ, Túi xách da nữ 250.000đ); không laptop/chuột/điện tử, không sản phẩm QA/XSS/payload của phiên khác. 2. Tên khách tiếng Việt có dấu. 3. Không nút "thử tạo sản phẩm giá âm" ở màn thường — công cụ đó chỉ nằm trong mục "Nâng cao: công cụ kiểm thử quy tắc dữ liệu" đóng sẵn; trang chính không còn chip/nhắc "chặn sản phẩm giá âm".
- **PASS/FAIL:** PASS khi đủ 3 ý. FAIL nếu còn dữ liệu QA/XSS, sản phẩm điện tử lẫn trong shop thời trang, hoặc nút test nằm ngoài Nâng cao.
- **Hậu điều kiện:** Không sửa dữ liệu mẫu; ghi ảnh chụp danh sách sản phẩm làm bằng chứng.
