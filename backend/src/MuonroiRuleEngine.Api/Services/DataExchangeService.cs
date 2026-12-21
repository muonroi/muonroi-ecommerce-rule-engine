using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Excel/CSV import for products/customers + CSV export for every dynamic
/// entity. Import is partial-success: valid rows land, invalid rows come back
/// with a Vietnamese reason per row (row number = spreadsheet row, header = 1).
/// Existing records are matched inside the caller's tenant only — products by
/// SKU, customers by email — and updated instead of duplicated.
/// </summary>
public sealed class DataExchangeService(AppDbContext db)
{
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxRows = 1000;
    private const int MaxReportedErrors = 100;

    public sealed record RowError(int Row, string Message);
    public sealed record ImportResult(
        string Entity, int TotalRows, int Created, int Updated, int Failed,
        IReadOnlyList<RowError> Errors, string Message);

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
    };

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
            throw new FormatException("Chỉ nhập được Sản phẩm hoặc Khách hàng. Hãy chọn đúng loại dữ liệu rồi thử lại.");
        if (bytes.Length == 0)
            throw new FormatException("File trống — hãy tải file mẫu, điền dữ liệu rồi nhập lại.");
        if (bytes.Length > MaxFileBytes)
            throw new FormatException(
                $"File quá lớn ({bytes.Length / 1024} KB). Giới hạn {MaxFileBytes / 1024 / 1024} MB — hãy chia nhỏ file rồi nhập từng phần.");

        TabularData.Table table = TabularData.Parse(bytes, fileName, contentType);
        if (table.Rows.Count > MaxRows)
            throw new FormatException(
                $"File có {table.Rows.Count} dòng, vượt giới hạn {MaxRows} dòng mỗi lần nhập. Hãy chia nhỏ file.");

        Column[] cols = ImportColumns[entity];
        Dictionary<string, int> columnIndex = MapHeaders(table.Headers, cols, entity);

        // Existing tenant records for dedupe (never touches other tenants).
        List<DynamicRecord> existing = await db.DynamicRecords
            .Where(r => r.TenantId == tenantId && r.Entity == entity).ToListAsync(ct);
        string keyField = entity == "products" ? "sku" : "email";
        var byKey = new Dictionary<string, DynamicRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (DynamicRecord rec in existing)
        {
            string? key = DynamicWorkflowEngine.ParseRecordJson(rec.DataJson)
                .TryGetValue(keyField, out object? v) ? v?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(key)) byKey[key.Trim()] = rec;
        }

        int created = 0, updated = 0;
        var errors = new List<RowError>();
        for (int i = 0; i < table.Rows.Count; i++)
        {
            int rowNumber = i + 2; // header is spreadsheet row 1
            string[] row = table.Rows[i];
            string Cell(string field) =>
                columnIndex.TryGetValue(field, out int idx) && idx < row.Length ? row[idx].Trim() : "";
            try
            {
                Dictionary<string, object?> record = entity == "products"
                    ? ValidateProduct(Cell) : ValidateCustomer(Cell);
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
                    created++;
                }
            }
            catch (FormatException ex)
            {
                if (errors.Count < MaxReportedErrors) errors.Add(new RowError(rowNumber, ex.Message));
            }
        }
        await db.SaveChangesAsync(ct);
        int failed = table.Rows.Count - created - updated;
        string label = entity == "products" ? "sản phẩm" : "khách hàng";
        string message = failed == 0
            ? $"Nhập xong: {created} {label} mới, {updated} {label} được cập nhật."
            : $"Nhập xong: {created} mới, {updated} cập nhật, {failed} dòng lỗi (xem chi tiết bên dưới, sửa rồi nhập lại các dòng đó).";
        return new ImportResult(entity, table.Rows.Count, created, updated, failed, errors, message);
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
        if (!map.ContainsKey("name"))
        {
            string expected = string.Join(", ", cols.Select(c => c.Header));
            throw new FormatException(
                $"Không tìm thấy cột tên trong file. Dòng đầu tiên phải là tiêu đề cột, ví dụ: {expected}. " +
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
