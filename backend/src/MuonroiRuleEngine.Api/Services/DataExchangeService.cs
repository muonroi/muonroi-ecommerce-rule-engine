using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Excel/CSV import for products/customers/orders + CSV export for every dynamic
/// entity. Import is partial-success: valid rows land, invalid rows come back
/// with a Vietnamese reason per row (row number = spreadsheet row, header = 1).
/// Existing records are matched inside the caller's tenant only — products by
/// SKU, customers by email, orders by order code (mã đơn) — and updated
/// instead of duplicated. Orders without a code always create a new record.
///
/// P5: newly created records (never updated ones) fire published
/// data-trigger automation workflows + CRUD "After" rules via
/// DataTriggerService, so importing a 650.000đ order runs the published
/// "notify ops ≥ 500.000đ" workflow and leaves run history. Re-importing
/// the same mã đơn updates the order and does not re-run anything.
/// </summary>
public sealed class DataExchangeService(AppDbContext db, AuditService? audit = null,
    DataTriggerService? dataTrigger = null,
    Muonroi.RuleEngine.DecisionTable.IDecisionTableExecutor? tableExecutor = null)
{
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxRows = 1000;
    private const int MaxReportedErrors = 100;

    public sealed record RowError(int Row, string Message);
    public sealed record ImportResult(
        string Entity, int TotalRows, int Created, int Updated, int Failed,
        IReadOnlyList<RowError> Errors, string Message,
        int WorkflowsTriggered = 0, int WorkflowsBlockedByQuota = 0);

    /// <summary>Column spec: field name, Vietnamese header, accepted aliases, sample.</summary>
    private sealed record Column(string Field, string Header, string[] Aliases, string Sample);

    private static readonly Dictionary<string, Column[]> ImportColumns = new()
    {
        ["products"] =
        [
            new("name", "Tên sản phẩm", ["name", "tên", "ten san pham", "tên sản phẩm"], "Áo thun basic"),
            new("sku", "SKU", ["sku", "mã sản phẩm", "ma san pham", "mã hàng"], "AO-001"),
            new("price", "Giá", ["price", "giá", "gia", "giá bán"], "199000"),
            new("stock", "Tồn kho", ["stock", "tồn kho", "ton kho", "số lượng"], "50"),
            new("category", "Danh mục", ["category", "danh mục", "danh muc", "loại"], "fashion")
        ],
        ["customers"] =
        [
            new("name", "Tên khách", ["name", "tên", "tên khách", "ten khach", "họ tên"], "Nguyễn Văn A"),
            new("email", "Email", ["email", "e-mail", "thư điện tử"], "khach@example.com"),
            new("tier", "Hạng", ["tier", "hạng", "hang", "hạng khách"], "standard"),
            new("totalSpent", "Tổng đã chi", ["totalspent", "tổng đã chi", "tong da chi", "đã chi"], "1500000"),
            new("lastOrderDays", "Ngày từ đơn cuối", ["lastorderdays", "ngày từ đơn cuối", "ngay tu don cuoi"], "30")
        ]
        ,
        ["orders"] =
        [
            new("code", "Mã đơn", ["code", "mã đơn", "ma don", "mã đơn hàng", "order code", "ordercode"], "DH-001"),
            new("customerName", "Khách hàng", ["customername", "khách hàng", "khach hang", "tên khách", "customer", "name"], "Nguyễn Văn A"),
            // Nhập tạm tính trước khuyến mãi/thuế/ship; máy chủ chốt tổng
            // phải trả như xem trước wizard (P6-A).
            new("total", "Tổng tiền (tạm tính, chưa thuế/ship)", ["total", "tổng tiền", "tong tien", "tổng", "thành tiền", "tạm tính", "tổng phải trả (gồm thuế/phí ship)", "tổng tiền (tạm tính, chưa thuế/ship)"], "600000"),
            new("region", "Khu vực giao", ["region", "khu vực giao", "khu vực"], "VN-HCM"),
            new("country", "Quốc gia giao hàng", ["country", "quốc gia giao hàng", "quốc gia"], "VN"),
            new("quantity", "Số lượng", ["quantity", "số lượng", "so luong", "sl"], "2"),
            new("status", "Trạng thái", ["status", "trạng thái", "trang thai", "tình trạng"], "paid")
        ]
    };

    /// <summary>Optional order columns understood on import but kept out
    /// of the template: an exported orders CSV carries them, and
    /// re-importing it must reuse originalTotal as the base instead of
    /// discounting the already-discounted total a second time (P5-A).</summary>
    private static readonly Column[] OrderRoundTripColumns =
    [
        new("originalTotal", "Tạm tính trước khuyến mãi", ["originaltotal", "tổng trước khuyến mãi", "tạm tính trước khuyến mãi"], ""),
        new("promotionDiscount", "Giảm khuyến mãi tự động", ["promotiondiscount", "giảm khuyến mãi tự động"], ""),
        new("merchandiseTotal", "Tiền hàng sau giảm", ["merchandisetotal", "tiền hàng sau giảm"], ""),
        new("shippingFee", "Phí vận chuyển", ["shippingfee", "phí vận chuyển"], ""),
        new("taxAmount", "Thuế", ["taxamount", "thuế"], ""),
        new("promotionNote", "Giải thích tiền đơn", ["promotionnote", "giải thích khuyến mãi", "giải thích tiền đơn"], "")
    ];

    public static bool CanImport(string entity) => ImportColumns.ContainsKey(entity.ToLowerInvariant());

    public static (string[] Headers, string[] Sample) Template(string entity)
    {
        Column[] cols = ImportColumns[entity.ToLowerInvariant()];
        return (cols.Select(c => c.Header).ToArray(), cols.Select(c => c.Sample).ToArray());
    }

    public async Task<ImportResult> ImportAsync(
        string tenantId, string entity, byte[] bytes, string fileName, string? contentType,
        CancellationToken ct)
    {
        entity = entity.ToLowerInvariant();
        if (!CanImport(entity))
            throw new FormatException("Chỉ nhập được Sản phẩm, Khách hàng hoặc Đơn hàng. Hãy chọn đúng loại dữ liệu rồi thử lại.");
        if (bytes.Length == 0)
            throw new FormatException("File trống — hãy tải file mẫu, điền dữ liệu rồi nhập lại.");
        if (bytes.Length > MaxFileBytes)
            throw new FormatException(
                $"File quá lớn ({bytes.Length / 1024} KB). Giới hạn {MaxFileBytes / 1024 / 1024} MB — hãy chia nhỏ file rồi nhập từng phần.");

        TabularData.Table table = TabularData.Parse(bytes, fileName, contentType);
        if (table.Rows.Count > MaxRows)
            throw new FormatException(
                $"File có {table.Rows.Count} dòng, vượt giới hạn {MaxRows} dòng mỗi lần nhập. Hãy chia nhỏ file.");

        Column[] cols = entity == "orders"
            ? [.. ImportColumns[entity], .. OrderRoundTripColumns]
            : ImportColumns[entity];
        Dictionary<string, int> columnIndex = MapHeaders(table.Headers, cols, entity);

        // Existing tenant records for dedupe (never touches other tenants).
        List<DynamicRecord> existing = await db.DynamicRecords
            .Where(r => r.TenantId == tenantId && r.Entity == entity).ToListAsync(ct);
        string keyField = entity switch { "products" => "sku", "orders" => "code", _ => "email" };
        var byKey = new Dictionary<string, DynamicRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (DynamicRecord rec in existing)
        {
            string? key = DynamicWorkflowEngine.ParseRecordJson(rec.DataJson)
                .TryGetValue(keyField, out object? v) ? v?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(key)) byKey[key.Trim()] = rec;
        }

        // P5-A: imported orders get enabled no-code promotions by
        // themselves, same as orders created in Dữ liệu.
        IReadOnlyList<PromotionRule> autoPromotions = entity == "orders"
            ? await AutoPromotionService.LatestAsync(db, tenantId, ct) : [];
        int promoAppliedOrders = 0;
        decimal promoDiscountTotal = 0m;
        var promoAuditDetails = new List<string>();

        int created = 0, updated = 0;
        var errors = new List<RowError>();
        var createdRecords = new List<(DynamicRecord Record, Dictionary<string, object?> Facts)>();
        for (int i = 0; i < table.Rows.Count; i++)
        {
            int rowNumber = i + 2; // header is spreadsheet row 1
            string[] row = table.Rows[i];
            string Cell(string field) =>
                columnIndex.TryGetValue(field, out int idx) && idx < row.Length ? row[idx].Trim() : "";
            try
            {
                Dictionary<string, object?> record = entity switch
                {
                    "products" => ValidateProduct(Cell),
                    "orders" => ValidateOrder(Cell),
                    _ => ValidateCustomer(Cell)
                };
                if (entity == "orders")
                {
                    decimal discount = await AutoPromotionService.ApplyToOrderRecordAsync(
                        db, tenantId, record, previous: null, ct, autoPromotions,
                        tableExecutor);
                    if (discount > 0)
                    {
                        promoAppliedOrders++;
                        promoDiscountTotal += discount;
                        string code = record.TryGetValue("code", out object? cv) &&
                                      !string.IsNullOrWhiteSpace(cv?.ToString())
                            ? $"đơn {cv}" : $"đơn dòng {rowNumber}";
                        promoAuditDetails.Add(
                            $"Khuyến mãi tự động (không mã) đã giảm " +
                            $"{Domain.VndMoney.Format(discount)} cho {code} nhập từ file " +
                            $"của khách {record.GetValueOrDefault("customerName")}: " +
                            $"{record.GetValueOrDefault("promotionNote")}");
                    }
                }
                string key = record.TryGetValue(keyField, out object? kv)
                    ? kv?.ToString()?.Trim() ?? "" : "";
                if (key.Length > 0 && byKey.TryGetValue(key, out DynamicRecord? found))
                {
                    found.DataJson = JsonSerializer.Serialize(record, SeedData.JsonOptions);
                    found.UpdatedAt = DateTime.UtcNow;
                    updated++;
                }
                else
                {
                    var fresh = new DynamicRecord
                    {
                        TenantId = tenantId, Entity = entity,
                        DataJson = JsonSerializer.Serialize(record, SeedData.JsonOptions)
                    };
                    db.DynamicRecords.Add(fresh);
                    if (key.Length > 0) byKey[key] = fresh; // dup inside file = update
                    createdRecords.Add((fresh, record));
                    created++;
                }
            }
            catch (FormatException ex)
            {
                if (errors.Count < MaxReportedErrors) errors.Add(new RowError(rowNumber, ex.Message));
            }
        }
        await db.SaveChangesAsync(ct);
        if (audit is not null)
            foreach (string details in promoAuditDetails)
                await audit.RecordAsync(tenantId, "", "promotion.auto.applied",
                    details, targetType: "Promotion", ct: ct);

        // P5: only newly created records trigger published data-trigger
        // workflows (updated/re-imported rows never re-run). Facts are
        // re-read from the saved record so a duplicate row later in the
        // same file (create-then-update) triggers with final values.
        DataTriggerService.Outcome outcome = DataTriggerService.Outcome.Empty;
        if (dataTrigger is not null && createdRecords.Count > 0)
        {
            outcome = await dataTrigger.RunForCreatedRecordsAsync(
                tenantId, entity,
                createdRecords.Select(c => new DataTriggerService.CreatedRecord(
                    c.Record.Id,
                    DynamicWorkflowEngine.ParseRecordJson(c.Record.DataJson))).ToList(),
                DataTriggerService.SourceImport, includeCrudAfter: true, ct);
        }

        int failed = table.Rows.Count - created - updated;
        string label = entity switch { "products" => "sản phẩm", "orders" => "đơn hàng", _ => "khách hàng" };
        string message = failed == 0
            ? $"Nhập xong: {created} {label} mới, {updated} {label} được cập nhật."
            : $"Nhập xong {label}: {created} mới, {updated} cập nhật, {failed} dòng lỗi (xem chi tiết bên dưới, sửa rồi nhập lại các dòng đó).";
        if (promoAppliedOrders > 0)
            message += $" {promoAppliedOrders} đơn đủ điều kiện đã tự được giảm tổng " +
                       $"{Domain.VndMoney.Format(promoDiscountTotal)} nhờ khuyến mãi " +
                       "không mã đang bật (xem cột Giảm khuyến mãi tự động + Giải thích " +
                       "khuyến mãi ở từng đơn).";
        if (outcome.Ran > 0)
            message += $" Đã tự chạy {outcome.Ran} lượt quy trình đã xuất bản " +
                       $"({string.Join(", ", outcome.WorkflowNames)}) cho {label} mới — " +
                       "xem chi tiết ở Lịch sử chạy.";
        if (outcome.BlockedByQuota > 0)
            message += $" Có {outcome.BlockedByQuota} lượt quy trình chưa chạy vì hết hạn mức " +
                       "lượt chạy trong tháng (đã ghi Nhật ký); dữ liệu vẫn nhập bình thường, " +
                       "nâng gói ở “Gói & thanh toán” để chạy tiếp.";
        return new ImportResult(entity, table.Rows.Count, created, updated, failed, errors, message,
            outcome.Ran, outcome.BlockedByQuota);
    }

    private static Dictionary<string, int> MapHeaders(
        IReadOnlyList<string> headers, Column[] cols, string entity)
    {
        var map = new Dictionary<string, int>();
        for (int i = 0; i < headers.Count; i++)
        {
            string h = headers[i].Trim().ToLowerInvariant();
            Column? col = cols.FirstOrDefault(c =>
                c.Header.Equals(headers[i].Trim(), StringComparison.OrdinalIgnoreCase) ||
                c.Aliases.Contains(h));
            if (col is not null && !map.ContainsKey(col.Field)) map[col.Field] = i;
        }
        string requiredField = entity == "orders" ? "customerName" : "name";
        if (!map.ContainsKey(requiredField))
        {
            string expected = string.Join(", ", cols.Select(c => c.Header));
            string requiredLabel = cols.First(c => c.Field == requiredField).Header;
            throw new FormatException(
                $"Không tìm thấy cột \"{requiredLabel}\" trong file. Dòng đầu tiên phải là tiêu đề cột, ví dụ: {expected}. " +
                "Hãy tải file mẫu để đối chiếu.");
        }
        return map;
    }

    private static Dictionary<string, object?> ValidateProduct(Func<string, string> cell)
    {
        string name = cell("name");
        if (name.Length == 0) throw new FormatException("Thiếu tên sản phẩm.");
        decimal price = RequiredNumber(cell("price"), "Giá");
        if (price < 0) throw new FormatException($"Giá không được âm (đang là {cell("price")}).");
        decimal stock = cell("stock").Length == 0 ? 0 : RequiredNumber(cell("stock"), "Tồn kho");
        if (stock < 0) throw new FormatException("Tồn kho không được âm.");
        string category = cell("category").ToLowerInvariant();
        category = category switch
        {
            "" or "general" or "chung" => "general",
            "electronics" or "điện tử" or "dien tu" => "electronics",
            "fashion" or "thời trang" or "thoi trang" => "fashion",
            _ => throw new FormatException(
                $"Danh mục '{cell("category")}' chưa đúng. Chọn một trong: electronics (điện tử), fashion (thời trang), general (chung).")
        };
        return new Dictionary<string, object?>
        {
            ["name"] = name, ["sku"] = cell("sku"), ["price"] = price,
            ["stock"] = stock, ["category"] = category
        };
    }

    private static Dictionary<string, object?> ValidateCustomer(Func<string, string> cell)
    {
        string name = cell("name");
        if (name.Length == 0) throw new FormatException("Thiếu tên khách.");
        string email = cell("email");
        if (email.Length > 0 && !IsEmail(email))
            throw new FormatException($"Email '{email}' chưa đúng định dạng (ví dụ: khach@example.com).");
        string tier = cell("tier").ToLowerInvariant();
        tier = tier switch
        {
            "" or "standard" or "thường" or "thuong" => "standard",
            "silver" or "bạc" or "bac" => "silver",
            "gold" or "vàng" or "vang" => "gold",
            "vip" => "vip",
            _ => throw new FormatException(
                $"Hạng khách '{cell("tier")}' chưa đúng. Chọn một trong: standard (thường), silver (bạc), gold (vàng), vip.")
        };
        decimal totalSpent = cell("totalSpent").Length == 0
            ? 0 : RequiredNumber(cell("totalSpent"), "Tổng đã chi");
        if (totalSpent < 0) throw new FormatException("Tổng đã chi không được âm.");
        decimal lastOrderDays = cell("lastOrderDays").Length == 0
            ? 0 : RequiredNumber(cell("lastOrderDays"), "Ngày từ đơn cuối");
        if (lastOrderDays < 0) throw new FormatException("Ngày từ đơn cuối không được âm.");
        return new Dictionary<string, object?>
        {
            ["name"] = name, ["email"] = email, ["tier"] = tier,
            ["totalSpent"] = totalSpent, ["lastOrderDays"] = lastOrderDays
        };
    }


    private static Dictionary<string, object?> ValidateOrder(Func<string, string> cell)
    {
        string customerName = cell("customerName");
        if (customerName.Length == 0) throw new FormatException("Thiếu tên khách hàng của đơn.");
        decimal total = RequiredNumber(cell("total"), "Tổng tiền");
        if (total < 0) throw new FormatException($"Tổng tiền không được âm (đang là {cell("total")}).");
        decimal quantity = cell("quantity").Length == 0 ? 1 : RequiredNumber(cell("quantity"), "Số lượng");
        if (quantity <= 0 || quantity != Math.Floor(quantity))
            throw new FormatException($"Số lượng '{cell("quantity")}' phải là số nguyên lớn hơn 0 (ví dụ: 1, 2, 3).");
        string status = cell("status").ToLowerInvariant();
        status = status switch
        {
            "" or "new" or "mới" or "moi" or "đơn mới" => "new",
            "paid" or "đã thanh toán" or "da thanh toan" or "đã trả" or "đã trả tiền" => "paid",
            "pending-approval" or "pending approval" or "chờ duyệt" or "cho duyet"
                or "cần duyệt" or "đang duyệt" => "pending-approval",
            "shipped" or "đã giao" or "da giao" or "đang giao" or "đã gửi" => "shipped",
            "cancelled" or "canceled" or "đã huỷ" or "đã hủy" or "da huy" or "huỷ" or "hủy" => "cancelled",
            _ => throw new FormatException(
                $"Trạng thái '{cell("status")}' chưa đúng. Chọn một trong: new (mới), paid (đã thanh toán), " +
                "pending-approval (chờ duyệt), shipped (đã giao), cancelled (đã huỷ).")
        };
        var record = new Dictionary<string, object?>
        {
            ["code"] = cell("code"), ["customerName"] = customerName, ["total"] = total,
            ["quantity"] = quantity, ["status"] = status
        };
        if (cell("region").Length > 0) record["region"] = cell("region");
        if (cell("country").Length > 0) record["country"] = cell("country");
        // Export round-trip columns (see OrderRoundTripColumns).
        if (cell("originalTotal").Length > 0)
            record["originalTotal"] = RequiredNumber(cell("originalTotal"), "Tạm tính trước khuyến mãi");
        if (cell("promotionDiscount").Length > 0)
            record["promotionDiscount"] = RequiredNumber(cell("promotionDiscount"), "Giảm khuyến mãi tự động");
        if (cell("shippingFee").Length > 0)
            record["shippingFee"] = RequiredNumber(cell("shippingFee"), "Phí vận chuyển");
        if (cell("taxAmount").Length > 0)
            record["taxAmount"] = RequiredNumber(cell("taxAmount"), "Thuế");
        return record;
    }

    private static decimal RequiredNumber(string raw, string label)
    {
        if (raw.Length == 0) throw new FormatException($"Thiếu {label.ToLowerInvariant()}.");
        if (!TabularData.TryParseNumber(raw, out decimal value))
            throw new FormatException($"{label} '{raw}' không phải số. Ví dụ đúng: 199000 hoặc 199.000.");
        return value;
    }

    private static bool IsEmail(string email)
    {
        int at = email.IndexOf('@');
        return at > 0 && email.IndexOf('.', at) > at + 1 && !email.Contains(' ');
    }

    // ── Export ───────────────────────────────────────────────────────────────

    public async Task<byte[]> ExportCsvAsync(string tenantId, string entity, CancellationToken ct)
    {
        entity = entity.ToLowerInvariant();
        DynamicSchemas.EntityDef schema = DynamicSchemas.Find(entity)
            ?? throw new FormatException("Loại dữ liệu không tồn tại. Chọn: products, customers, orders, promotions.");
        List<DynamicRecord> records = await db.DynamicRecords.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Entity == entity)
            .OrderBy(r => r.Id).ToListAsync(ct);
        string[] headers = schema.Fields.Select(f => f.Label).ToArray();
        var rows = records.Select(r =>
        {
            Dictionary<string, object?> data = DynamicWorkflowEngine.ParseRecordJson(r.DataJson);
            return (IReadOnlyList<string>)schema.Fields.Select(f =>
                data.TryGetValue(f.Name, out object? v) ? FormatCell(v) : "").ToArray();
        });
        return TabularData.WriteCsv(headers, rows);
    }

    private static string FormatCell(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        decimal d => d.ToString("0.############################", CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
