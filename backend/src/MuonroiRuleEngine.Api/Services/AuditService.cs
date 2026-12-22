using System.Text.RegularExpressions;
using MuonroiRuleEngine.Api.Data;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>Durable tenant-scoped audit trail (AuditLogs table), shared by
/// billing/gating/studio actions so the admin audit view shows the main
/// user actions and every plan/quota block — not only admin CRUD.
///
/// P4-A (blind round 5): the shop-facing "Nhật ký hệ thống" page reads
/// GET /api/studio/logs, which used to serve ONLY the in-memory log ring
/// buffer. Audit rows written here (and direct AuditLogs adds) never
/// reached that page, so a user who created/revoked an API key, saved a
/// connection key, sent a notification, changed plan, hit quota and
/// published a workflow saw the log stop at the seed/sample entries.
/// LogsController now merges these durable rows into the same response
/// (see <see cref="LabelVi"/>/<see cref="LevelFor"/>), so both the admin
/// audit view and the system-log page show the full trail.</summary>
public sealed partial class AuditService(AppDbContext db)
{
    /// <summary>Vietnamese end-user label per audit action code. Unknown
    /// codes fall back to the raw code so nothing is silently hidden.</summary>
    public static string LabelVi(string? action) => action switch
    {
        "apikey.create" => "Tạo khoá API",
        "apikey.revoke" => "Thu hồi khoá API",
        "credential.create" => "Tạo khoá kết nối",
        "credential.save" => "Lưu khoá kết nối",
        "credential.delete" => "Xoá khoá kết nối",
        "credential.test" => "Kiểm tra khoá kết nối",
        "notify.sent" => "Gửi thông báo thành công",
        "notify.failed" => "Gửi thông báo thất bại",
        "notify.outbox" => "Thông báo chưa gửi thật (hộp thư đi)",
        "billing.change_plan" => "Nâng/hạ gói",
        "billing.checkout.simulated" => "Đổi gói (thanh toán giả lập)",
        "billing.cancel" or "billing.cancel_renewal" => "Huỷ gia hạn gói (giả lập)",
        "quota.blocked" => "Bị chặn hạn mức (quota)",
        "plan.gate_blocked" => "Bị chặn tính năng gói Pro",
        "workflow.publish" => "Xuất bản quy trình",
        "workflow.save_draft" => "Lưu nháp quy trình",
        "workflow.duplicate" => "Nhân bản quy trình",
        "workflow.rename" => "Đổi tên quy trình",
        "workflow.delete" => "Xoá quy trình",
        "pdf-template.publish" => "Xuất bản mẫu PDF",
        "pdf-template.save_draft" => "Lưu nháp mẫu PDF",
        "ruleset.publish" => "Xuất bản bộ quy tắc (ruleset)",
        "promotion.wizard.publish" => "Xuất bản khuyến mãi",
        "promotion.wizard.save" => "Lưu nháp khuyến mãi",
        "promotion.auto.applied" => "Khuyến mãi tự động đã giảm cho đơn",
        "promotion.auto.enable" => "Bật khuyến mãi tự động",
        "promotion.auto.disable" => "Tắt khuyến mãi tự động",
        "pricing.simulate" => "Chạy thử tính giá",
        "golden.capture" => "Lưu mốc bộ đơn mẫu",
        "orgunit.create" => "Tạo phòng ban",
        "orgunit.update" => "Cập nhật phòng ban",
        "orgunit.delete" => "Xoá phòng ban",
        "tenant.create" => "Tạo shop",
        "tenant.update" => "Cập nhật shop",
        "tenant.suspend" => "Tạm khoá shop",
        "tenant.activate" => "Mở lại shop",
        "user.create" => "Tạo người dùng",
        "user.update" => "Cập nhật người dùng",
        "user.suspend" => "Tạm khoá người dùng",
        "user.activate" => "Mở lại người dùng",
        "user.reset-password" => "Đặt lại mật khẩu",
        "impersonation.start" => "Bắt đầu đăng nhập thay mặt",
        "impersonation.stop" => "Kết thúc đăng nhập thay mặt",
        "demo.session.create" => "Tạo phiên dùng thử",
        "demo.reset" => "Đặt lại dữ liệu demo",
        "auth.logout" => "Đăng xuất",
        "auth.login" => "Đăng nhập",
        "auth.login_failed" => "Đăng nhập thất bại",
        "auth.register" => "Đăng ký tài khoản",
        _ => string.IsNullOrWhiteSpace(action) ? "Hoạt động" : action
    };

    private static readonly string[] KnownActions =
    [
        "apikey.create", "apikey.revoke", "credential.create", "credential.save",
        "credential.delete", "credential.test", "notify.sent", "notify.failed",
        "notify.outbox", "billing.change_plan", "billing.checkout.simulated",
        "billing.cancel", "billing.cancel_renewal", "quota.blocked",
        "plan.gate_blocked", "workflow.publish", "workflow.save_draft",
        "workflow.duplicate", "workflow.rename", "workflow.delete",
        "pdf-template.publish", "pdf-template.save_draft", "ruleset.publish",
        "promotion.wizard.publish", "promotion.wizard.save",
        "promotion.auto.applied", "promotion.auto.enable",
        "promotion.auto.disable", "pricing.simulate", "golden.capture",
        "orgunit.create",
        "orgunit.update", "orgunit.delete", "tenant.create", "tenant.update",
        "tenant.suspend", "tenant.activate", "user.create", "user.update",
        "user.suspend", "user.activate", "user.reset-password",
        "impersonation.start", "impersonation.stop", "demo.session.create",
        "demo.reset", "auth.logout", "auth.login", "auth.login_failed",
        "auth.register"
    ];

    /// <summary>Action codes whose Vietnamese label contains the needle,
    /// so searching the Nhật ký page by the displayed label (e.g. "gửi
    /// thông báo thất bại") finds rows whose stored details use other
    /// wording.</summary>
    public static string[] ActionsMatchingLabel(string needle) =>
        KnownActions
            .Where(a => LabelVi(a).Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToArray();

    /// <summary>Log level for the merged Nhật ký view: blocks and failed
    /// sends are Warning so they stand out (and the level filter works),
    /// everything else is Information.</summary>
    public static string LevelFor(string? action, string? details)
    {
        if (action is "quota.blocked" or "plan.gate_blocked" or "notify.failed"
            or "notify.outbox" or "auth.login_failed")
            return "Warning";
        if (action == "credential.test" &&
            (details?.Contains("thất bại", StringComparison.OrdinalIgnoreCase) ?? false))
            return "Warning";
        return "Information";
    }

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"muonroi_[0-9a-fA-F]{16,}")]
    private static partial Regex ApiKeyPattern();

    [GeneratedRegex(@"(?i)\b(password|passwd|secret|token|api[-_ ]?key|authorization)\b\s*[:=]\s*\S+")]
    private static partial Regex SecretAssignmentPattern();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._\-]{8,}")]
    private static partial Regex BearerPattern();

    // MSEC307 (wave15): stack frames / exception detail must never reach
    // the tenant Nhật ký (durable journal) — type names, method frames
    // and source paths fingerprint the server internals. The full
    // exception stays in the server-side console log (ECS provider);
    // only this tenant-facing copy is scrubbed, at write time
    // (DurableLogWriter / RecordAsync) and again on the way out
    // (LogsController), so pre-existing rows are covered too.
    [GeneratedRegex(@"(?im)^[ \t]*(?:at\s+[\w.$<>+\[\], ]+\(.*\)|---\s*End of .*|---\+.*)$")]
    private static partial Regex StackFrameLinePattern();

    [GeneratedRegex(@"(?i)\s*\|\s*[\w.]+(?:Exception|Error)\s*:.*$", RegexOptions.Singleline)]
    private static partial Regex ExceptionTailPattern();

    [GeneratedRegex(@"(?i)(?:^|\s)(?:[\w.]+\.)?[\w]+(?:Exception|Error)\s*:\s*[^\n]*")]
    private static partial Regex ExceptionHeaderPattern();

    [GeneratedRegex(@"(?i)\b[\w./\\-]+\.cs(?::line\s*\d+)?\b")]
    private static partial Regex SourcePathPattern();

    // MSEC307 (wave15 licensed audit): framework type/category names
    // embedded in a log message (Microsoft.AspNetCore.Hosting...,
    // System.InvalidOperationException, "StackTrace") fingerprint the
    // server stack in the tenant Nhật ký just like a stack frame does.
    [GeneratedRegex(@"(?i)\b(?:Microsoft\.(?:AspNetCore|EntityFrameworkCore|Extensions)|System)\.[\w.]+")]
    private static partial Regex FrameworkTypePattern();

    [GeneratedRegex(@"(?i)\bStackTrace\b")]
    private static partial Regex StackTraceWordPattern();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpacePattern();

    /// <summary>Last-line scrub for audit/log details shown to end users:
    /// secrets (callers already record only name/last4, but a provider
    /// error string must never smuggle a webhook URL or raw API key into
    /// the Nhật ký page) and exception/stack-trace detail (MSEC307).</summary>
    public static string SanitizeDetails(string? details, int maxLength = 600)
    {
        if (string.IsNullOrWhiteSpace(details)) return string.Empty;
        string text = StackFrameLinePattern().Replace(details, "");
        text = ExceptionTailPattern().Replace(text, " | [chi tiết lỗi hệ thống đã ẩn]");
        text = ExceptionHeaderPattern().Replace(text, " [chi tiết lỗi hệ thống đã ẩn]");
        text = SourcePathPattern().Replace(text, "[đường dẫn mã nguồn đã ẩn]");
        text = FrameworkTypePattern().Replace(text, "[chi tiết hệ thống đã ẩn]");
        text = StackTraceWordPattern().Replace(text, "[chi tiết hệ thống đã ẩn]");
        text = UrlPattern().Replace(text, "[địa chỉ đã ẩn]");
        text = ApiKeyPattern().Replace(text, "[khoá đã ẩn]");
        text = BearerPattern().Replace(text, "Bearer [đã ẩn]");
        text = SecretAssignmentPattern().Replace(text, "$1=[đã ẩn]");
        // Collapse blank lines / double spaces left by removed frames.
        text = string.Join("\n", text.Split('\n')
            .Select(line => MultiSpacePattern().Replace(line, " ").Trim())
            .Where(line => line.Length > 0));
        return text.Length <= maxLength ? text : text[..maxLength] + "…";
    }

    /// <summary>MSEC307: logger category shown in the tenant Nhật ký.
    /// Framework categories (Microsoft.AspNetCore.Hosting.Diagnostics,
    /// Microsoft.EntityFrameworkCore.Database.Command, System.*) reveal
    /// server internals and are collapsed to a neutral label; app
    /// categories keep only their last segment (the UI already displays
    /// just that part).</summary>
    public static string SanitizeCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return "Hệ thống";
        string trimmed = category.Trim();
        if (trimmed.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("Npgsql", StringComparison.OrdinalIgnoreCase))
            return "Hệ thống";
        int dot = trimmed.LastIndexOf('.');
        return dot >= 0 && dot + 1 < trimmed.Length
            ? trimmed[(dot + 1)..] : trimmed;
    }

    /// <summary>Actions whose merged-log level is Warning (see LevelFor);
    /// the durable logs query uses this to filter in the database.</summary>
    public static readonly string[] WarningActions =
        ["quota.blocked", "plan.gate_blocked", "notify.failed",
         "notify.outbox", "auth.login_failed"];

    public async Task RecordAsync(string tenantId, string actorEmail, string action,
        string details, int actorUserId = 0, string targetType = "Tenant",
        string? targetId = null, CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            ActorEmail = actorEmail ?? string.Empty,
            Action = action,
            TargetType = targetType,
            TargetId = targetId ?? tenantId,
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId,
            Details = SanitizeDetails(details)
        });
        await db.SaveChangesAsync(ct);
    }
}
