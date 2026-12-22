using Microsoft.AspNetCore.Mvc;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Tenant resolution for the P1 endpoints: a signed-in user is always pinned
/// to their own tenant (a different tenantId in the query is refused, host
/// admins excepted); an ApiKey caller may name the tenant; anonymous callers
/// are refused outright — import/export/credentials never run unauthenticated.
/// </summary>
internal static class TenantAccess
{
    public static async Task<(string? TenantId, IActionResult? Error)> ResolveAsync(
        ControllerBase controller, AppDbContext db, UserAuthService auth,
        IConfiguration config, string? requestedTenant,
        string? requiredPermission = null, CancellationToken ct = default)
    {
        // Fresh DB session (suspend/permission changes apply immediately),
        // same as CredentialsController; ApiKey caller below is the fallback.
        UserAuthService.FreshSession fresh =
            await auth.ResolveFreshAsync(db, controller.HttpContext, ct);
        UserAuthService.SessionUser? user = fresh.Ok ? fresh.User : null;
        if (user is not null)
        {
            if (requiredPermission is not null && !user.Has(requiredPermission))
                return (null, controller.StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = $"Tài khoản của bạn chưa có quyền {requiredPermission}. " +
                            "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
                }));
            if (!user.IsHostAdmin && !string.IsNullOrWhiteSpace(requestedTenant) &&
                !string.Equals(requestedTenant, user.TenantId, StringComparison.OrdinalIgnoreCase))
                return (null, controller.StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "Bạn chỉ thao tác được dữ liệu của shop mình. " +
                            "Hãy đăng nhập bằng tài khoản thuộc shop đó."
                }));
            return (user.IsHostAdmin && !string.IsNullOrWhiteSpace(requestedTenant)
                ? requestedTenant : user.TenantId, null);
        }
        string? apiKey = config["ApiKey"];
        if (!string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(controller.Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal))
            return (string.IsNullOrWhiteSpace(requestedTenant) ? "default" : requestedTenant, null);
        return (null, controller.Unauthorized(new
        {
            error = "Bạn cần đăng nhập để nhập/xuất dữ liệu và cấu hình kênh thông báo. " +
                    "Bấm “Đăng nhập” ở Muonroi Studio — có sẵn tài khoản demo để thử ngay."
        }));
    }
}

/// <summary>Excel/CSV import (products/customers/orders), template download, CSV export.</summary>
[ApiController]
[Route("api/data")]
public sealed class DataExchangeController(
    DataExchangeService exchange, AppDbContext db, UserAuthService auth,
    IConfiguration config) : ControllerBase
{
    /// <summary>Download the import template: ?format=csv|xlsx (default xlsx).</summary>
    [HttpGet("{entity}/template")]
    public async Task<IActionResult> Template(string entity, [FromQuery] string format = "xlsx",
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? _, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.DashboardView, ct);
        if (error is not null) return error;
        entity = entity.ToLowerInvariant();
        if (!DataExchangeService.CanImport(entity))
            return BadRequest(new { error = "Chỉ có file mẫu cho Sản phẩm, Khách hàng hoặc Đơn hàng." });
        (string[] headers, string[] sample) = DataExchangeService.Template(entity);
        string label = entity switch { "products" => "san-pham", "orders" => "don-hang", _ => "khach-hang" };
        return format.Equals("csv", StringComparison.OrdinalIgnoreCase)
            ? File(TabularData.WriteCsv(headers, [sample]), "text/csv; charset=utf-8",
                $"mau-nhap-{label}.csv")
            : File(TabularData.WriteXlsx(entity, headers, [sample]),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"mau-nhap-{label}.xlsx");
    }

    /// <summary>Import a CSV/XLSX file (multipart form field "file").
    /// Partial success: valid rows import, row errors come back in Vietnamese.</summary>
    [HttpPost("{entity}/import")]
    [RequestSizeLimit(DataExchangeService.MaxFileBytes + 64 * 1024)]
    public async Task<IActionResult> Import(string entity, IFormFile? file,
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Chưa chọn file. Hãy chọn file CSV hoặc Excel (.xlsx) rồi bấm Nhập." });
        if (file.Length > DataExchangeService.MaxFileBytes)
            return BadRequest(new
            {
                error = $"File quá lớn ({file.Length / 1024} KB). Giới hạn " +
                        $"{DataExchangeService.MaxFileBytes / 1024 / 1024} MB — hãy chia nhỏ file rồi nhập từng phần."
            });
        string name = file.FileName ?? "";
        if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new
            {
                error = "Định dạng file chưa đúng. Hãy dùng file .csv hoặc .xlsx " +
                        "(Excel cũ .xls: mở bằng Excel rồi Lưu thành .xlsx)."
            });
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        try
        {
            DataExchangeService.ImportResult result = await exchange.ImportAsync(
                tenant!, entity, ms.ToArray(), name, file.ContentType, ct);
            return Ok(new
            {
                result.Entity, result.TotalRows, result.Created, result.Updated,
                result.Failed, result.Message,
                result.WorkflowsTriggered, result.WorkflowsBlockedByQuota,
                errors = result.Errors.Select(e => new { row = e.Row, message = e.Message })
            });
        }
        catch (FormatException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidDataException)
        {
            return BadRequest(new
            {
                error = "Không đọc được file Excel này (file hỏng hoặc không phải .xlsx thật). " +
                        "Hãy mở bằng Excel/Google Sheets, lưu lại dạng .xlsx rồi nhập lại."
            });
        }
    }

    /// <summary>Export an entity as CSV (UTF-8 BOM, opens cleanly in Excel).</summary>
    [HttpGet("{entity}/export")]
    public async Task<IActionResult> Export(string entity,
        [FromQuery] string? tenantId = null, CancellationToken ct = default)
    {
        (string? tenant, IActionResult? error) = await TenantAccess.ResolveAsync(
            this, db, auth, config, tenantId, Permissions.WorkflowsManage, ct);
        if (error is not null) return error;
        try
        {
            byte[] csv = await exchange.ExportCsvAsync(tenant!, entity, ct);
            return File(csv, "text/csv; charset=utf-8",
                $"{entity.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv");
        }
        catch (FormatException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
