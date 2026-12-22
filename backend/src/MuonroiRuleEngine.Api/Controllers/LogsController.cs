using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Logging;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// In-Studio log viewer ("Nhật ký hệ thống"), P7-B durable edition: both
/// halves now come from the database — the tenant audit trail (AuditLogs:
/// API key create/revoke, connection-key save/test, external sends, plan
/// changes, quota/plan blocks, draft/publish, login/logout, …) and the
/// persisted system log (SystemLogs, written by DurableLogWriter). The old
/// 500-entry in-memory ring buffer is no longer read here, so a container
/// restart does not wipe the page.
///
/// Filters: level, type (audit|system), action (audit action code), from/to
/// (ISO-8601 UTC), q (keyword over displayed fields + Vietnamese action
/// label). Pagination: page/pageSize (legacy take = pageSize). Export:
/// GET /api/studio/logs/export?format=csv|json with the same filters
/// (capped at 10,000 rows). Retention: system log 90 days, audit 365 days
/// by default (Audit:RetentionDays / Audit:AuditRetentionDays), reported
/// in every response. Login is ALWAYS required; a tenant session only
/// sees its own tenant, host admin / valid ApiKey sees everything
/// including untagged system entries. Secrets are scrubbed at write time
/// and again on the way out.
/// </summary>
[ApiController]
[Route("api/studio/logs")]
public sealed class LogsController(
    AppDbContext db, UserAuthService auth, IConfiguration configuration,
    DurableLogWriter writer) : ControllerBase
{
    private const int MaxExportRows = 10_000;

    private sealed record Scope(bool Ok, IActionResult? Error,
        string? TenantId, bool AllTenants);

    private async Task<Scope> ResolveScopeAsync(CancellationToken ct)
    {
        string? apiKey = configuration["ApiKey"];
        bool apiKeyOk = !string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(Request.Headers["X-Api-Key"], apiKey,
                StringComparison.Ordinal);
        if (apiKeyOk) return new Scope(true, null, null, true);
        UserAuthService.FreshSession fresh =
            await auth.ResolveFreshAsync(db, HttpContext, ct);
        if (!fresh.Ok)
            return new Scope(false, StatusCode(fresh.Status, new
            {
                error = fresh.Status == StatusCodes.Status401Unauthorized
                    ? "Bạn cần đăng nhập để xem nhật ký hệ thống. " +
                      "Hãy đăng nhập ở Muonroi Studio — có sẵn tài khoản demo để thử ngay."
                    : fresh.Error
            }), null, false);
        UserAuthService.SessionUser user = fresh.User!;
        if (!user.Has(Permissions.SettingsManage))
            return new Scope(false, StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"Tài khoản của bạn chưa có quyền {Permissions.SettingsManage}. " +
                        "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
            }), null, false);
        return new Scope(true, null, user.TenantId, user.IsHostAdmin);
    }

    private sealed record Entry(DateTime TimeUtc, string Level, string Category,
        string Message, string? TenantId, string Source, string? Action,
        string? ActionLabelVi, string? ActorEmail,
        IReadOnlyDictionary<string, string> Properties);

    private sealed record Filter(string? Level, string? Q, string? Type,
        string? Action, DateTime? FromUtc, DateTime? ToUtc);

    private static DateTime? ParseUtc(string? value) =>
        DateTimeOffset.TryParse(value, out DateTimeOffset parsed)
            ? parsed.UtcDateTime : null;

    private static Filter MakeFilter(string? level, string? q, string? type,
        string? source, string? action, string? from, string? to) => new(
        string.IsNullOrWhiteSpace(level) ? null : level.Trim(),
        string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
        (type ?? source)?.Trim().ToLowerInvariant() switch
        {
            "audit" => "audit",
            "system" => "system",
            _ => null
        },
        string.IsNullOrWhiteSpace(action) ? null : action.Trim(),
        ParseUtc(from), ParseUtc(to));

    private IQueryable<AuditLog> AuditQuery(Scope scope, Filter f)
    {
        IQueryable<AuditLog> query = db.AuditLogs.AsNoTracking();
        if (!scope.AllTenants) query = query.Where(a => a.TenantId == scope.TenantId);
        if (f.Action is not null) query = query.Where(a => a.Action == f.Action);
        if (f.FromUtc is { } from) query = query.Where(a => a.CreatedAt >= from);
        if (f.ToUtc is { } to) query = query.Where(a => a.CreatedAt <= to);
        if (f.Level is not null)
        {
            string[] warning = AuditService.WarningActions;
            if (string.Equals(f.Level, "Warning", StringComparison.OrdinalIgnoreCase))
                query = query.Where(a => warning.Contains(a.Action) ||
                    (a.Action == "credential.test" && a.Details.Contains("thất bại")));
            else if (string.Equals(f.Level, "Information",
                         StringComparison.OrdinalIgnoreCase))
                query = query.Where(a => !warning.Contains(a.Action) &&
                    !(a.Action == "credential.test" && a.Details.Contains("thất bại")));
            else
                query = query.Where(a => false); // audit rows are Info/Warning only
        }
        if (f.Q is not null)
        {
            string needle = f.Q;
            string[] labelActions = AuditService.ActionsMatchingLabel(needle);
            query = query.Where(a =>
                a.Action.Contains(needle) || a.Details.Contains(needle) ||
                a.ActorEmail.Contains(needle) || a.TenantId.Contains(needle) ||
                labelActions.Contains(a.Action));
        }
        return query;
    }

    private IQueryable<SystemLogEntry> SystemQuery(Scope scope, Filter f)
    {
        IQueryable<SystemLogEntry> query = db.SystemLogs.AsNoTracking();
        if (!scope.AllTenants)
            query = query.Where(l => l.TenantId == scope.TenantId);
        if (f.FromUtc is { } from) query = query.Where(l => l.CreatedAt >= from);
        if (f.ToUtc is { } to) query = query.Where(l => l.CreatedAt <= to);
        if (f.Level is not null)
        {
            string level = f.Level;
            query = query.Where(l => l.Level == level);
        }
        if (f.Q is not null)
        {
            string needle = f.Q;
            query = query.Where(l =>
                l.Message.Contains(needle) || l.Level.Contains(needle) ||
                l.Category.Contains(needle) ||
                (l.TenantId != null && l.TenantId.Contains(needle)) ||
                (l.CorrelationId != null && l.CorrelationId.Contains(needle)) ||
                (l.WorkflowRunId != null && l.WorkflowRunId.Contains(needle)));
        }
        return query;
    }

    private static Entry FromAudit(AuditLog a)
    {
        string label = AuditService.LabelVi(a.Action);
        string details = AuditService.SanitizeDetails(a.Details);
        string actor = string.IsNullOrWhiteSpace(a.ActorEmail)
            ? "" : $" — {a.ActorEmail}";
        return new Entry(
            DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc),
            AuditService.LevelFor(a.Action, a.Details), "Kiểm toán",
            details.Length > 0 ? $"{label}: {details}{actor}" : $"{label}{actor}",
            a.TenantId, "audit", a.Action, label, a.ActorEmail,
            new Dictionary<string, string>
            {
                ["Action"] = a.Action, ["ActorEmail"] = a.ActorEmail
            });
    }

    private static Entry FromSystem(SystemLogEntry l)
    {
        var props = new Dictionary<string, string>();
        if (l.CorrelationId is not null) props["CorrelationId"] = l.CorrelationId;
        if (l.WorkflowRunId is not null) props["WorkflowRunId"] = l.WorkflowRunId;
        return new Entry(
            DateTime.SpecifyKind(l.CreatedAt, DateTimeKind.Utc), l.Level,
            AuditService.SanitizeCategory(l.Category),
            AuditService.SanitizeDetails(l.Message, 2000),
            l.TenantId, "system", null, null, null, props);
    }

    /// <summary>Merged newest-first page across both durable sources.
    /// Fetches skip+pageSize from each source so neither can crowd the
    /// other out; totals are exact counts from the database.</summary>
    private async Task<(List<Entry> Page, int Total)> QueryAsync(
        Scope scope, Filter f, int skip, int take, CancellationToken ct)
    {
        bool wantAudit = f.Type != "system";
        bool wantSystem = f.Type != "audit" && f.Action is null;
        int fetch = skip + take;
        int total = 0;
        var merged = new List<Entry>();
        if (wantAudit)
        {
            IQueryable<AuditLog> q = AuditQuery(scope, f);
            total += await q.CountAsync(ct);
            merged.AddRange((await q.OrderByDescending(a => a.CreatedAt)
                .ThenByDescending(a => a.Id).Take(fetch).ToListAsync(ct))
                .Select(FromAudit));
        }
        if (wantSystem)
        {
            IQueryable<SystemLogEntry> q = SystemQuery(scope, f);
            total += await q.CountAsync(ct);
            merged.AddRange((await q.OrderByDescending(l => l.CreatedAt)
                .ThenByDescending(l => l.Id).Take(fetch).ToListAsync(ct))
                .Select(FromSystem));
        }
        List<Entry> page = merged.OrderByDescending(e => e.TimeUtc)
            .Skip(skip).Take(take).ToList();
        return (page, total);
    }

    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] string? level = null, [FromQuery] string? q = null,
        [FromQuery] string? type = null, [FromQuery] string? source = null,
        [FromQuery] string? action = null,
        [FromQuery] string? from = null, [FromQuery] string? to = null,
        [FromQuery][Range(1, 500)] int take = 100,
        [FromQuery][Range(1, 10000)] int page = 1,
        [FromQuery][Range(1, 500)] int? pageSize = null,
        CancellationToken ct = default)
    {
        Scope scope = await ResolveScopeAsync(ct);
        if (!scope.Ok) return scope.Error!;
        // A just-performed action's system-log line must already be visible.
        await writer.FlushAsync(ct);
        int size = Math.Clamp(pageSize ?? take, 1, 500);
        int skip = (Math.Max(1, page) - 1) * size;
        Filter filter = MakeFilter(level, q, type, source, action, from, to);
        (List<Entry> entries, int total) =
            await QueryAsync(scope, filter, skip, size, ct);
        return Ok(new
        {
            count = entries.Count,
            total,
            page = Math.Max(1, page),
            pageSize = size,
            totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)size),
            tenantId = scope.AllTenants ? null : scope.TenantId,
            scope = scope.AllTenants ? "all-tenants" : "own-tenant",
            durable = true,
            retentionDays = writer.SystemRetentionDays,
            auditRetentionDays = writer.AuditRetentionDays,
            note = "Nhật ký lưu bền trong cơ sở dữ liệu (kiểm toán shop + " +
                   "log hệ thống), khởi động lại máy chủ không mất. " +
                   $"Log hệ thống giữ {writer.SystemRetentionDays} ngày, " +
                   $"kiểm toán giữ {writer.AuditRetentionDays} ngày, " +
                   "đã che khoá bí mật. " +
                   (scope.AllTenants
                       ? "Hiển thị mọi shop (quản trị hệ thống). "
                       : "Chỉ hiển thị nhật ký của shop bạn. ") +
                   "Lọc theo mức, loại (kiểm toán/hệ thống), hành động, " +
                   "khoảng thời gian và từ khoá; xuất CSV/JSON ở nút Xuất.",
            entries = entries.Select(e => new
            {
                timeUtc = e.TimeUtc, level = e.Level, category = e.Category,
                message = e.Message, tenantId = e.TenantId,
                properties = e.Properties, source = e.Source,
                action = e.Action, actionLabelVi = e.ActionLabelVi,
                actorEmail = e.ActorEmail
            })
        });
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(
        [FromQuery] string format = "csv",
        [FromQuery] string? level = null, [FromQuery] string? q = null,
        [FromQuery] string? type = null, [FromQuery] string? source = null,
        [FromQuery] string? action = null,
        [FromQuery] string? from = null, [FromQuery] string? to = null,
        CancellationToken ct = default)
    {
        Scope scope = await ResolveScopeAsync(ct);
        if (!scope.Ok) return scope.Error!;
        await writer.FlushAsync(ct);
        Filter filter = MakeFilter(level, q, type, source, action, from, to);
        (List<Entry> entries, int total) =
            await QueryAsync(scope, filter, 0, MaxExportRows, ct);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        if (string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            var payload = new
            {
                exportedAtUtc = DateTime.UtcNow, total,
                exported = entries.Count, truncated = total > entries.Count,
                retentionDays = writer.SystemRetentionDays,
                auditRetentionDays = writer.AuditRetentionDays,
                entries = entries.Select(e => new
                {
                    timeUtc = e.TimeUtc, level = e.Level, source = e.Source,
                    action = e.Action, actionLabelVi = e.ActionLabelVi,
                    category = e.Category, message = e.Message,
                    tenantId = e.TenantId, actorEmail = e.ActorEmail
                })
            };
            return File(Encoding.UTF8.GetBytes(
                    System.Text.Json.JsonSerializer.Serialize(payload,
                        new System.Text.Json.JsonSerializerOptions
                            { WriteIndented = true })),
                "application/json", $"nhat-ky-{stamp}.json");
        }
        var csv = new StringBuilder();
        csv.AppendLine("timeUtc,level,source,action,actionLabelVi,category,tenantId,actorEmail,message");
        foreach (Entry e in entries)
        {
            csv.AppendLine(string.Join(",", new[]
            {
                e.TimeUtc.ToString("o"), e.Level, e.Source, e.Action ?? "",
                e.ActionLabelVi ?? "", e.Category, e.TenantId ?? "",
                e.ActorEmail ?? "", e.Message
            }.Select(CsvCell)));
        }
        // BOM so Excel reads Vietnamese correctly.
        byte[] bytes = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(bytes, "text/csv", $"nhat-ky-{stamp}.csv");

        static string CsvCell(string value) =>
            "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
