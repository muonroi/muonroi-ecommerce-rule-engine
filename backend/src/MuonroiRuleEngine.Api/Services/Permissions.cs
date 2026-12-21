using System.Text.Json;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// ASP.NET Zero-style permission model (pattern only, no framework):
/// host admin (platform side) manages tenants; each tenant has Admin/User
/// roles; permissions are per Studio feature. Admin gets every tenant
/// permission, User a limited set, host admin additionally tenants.manage.
/// An explicit per-user permission list (AppUser.PermissionsJson) overrides
/// the role default; tenants.manage is always stripped for non-host users.
/// </summary>
public static class Permissions
{
    public const string WorkflowsManage = "workflows.manage";
    public const string PdfManage = "pdf.manage";
    public const string CampaignsManage = "campaigns.manage";
    public const string UsersManage = "users.manage";
    public const string SettingsManage = "settings.manage";
    public const string CredentialsManage = "credentials.manage";
    public const string TenantsManage = "tenants.manage";
    public const string DashboardView = "dashboard.view";

    public const string RoleAdmin = "Admin";
    public const string RoleUser = "User";

    /// <summary>SaaS editions a tenant can be on (host-assigned, no billing yet).</summary>
    public static readonly string[] Editions = ["Free", "Licensed", "Enterprise"];

    /// <summary>Permission catalog with Vietnamese labels for admin UI / options API.
    /// tenants.manage is host-only and never grantable to tenant users.</summary>
    public static readonly (string Key, string LabelVi)[] Catalog =
    [
        (WorkflowsManage, "Quản lý quy trình"),
        (PdfManage, "Quản lý mẫu PDF"),
        (CampaignsManage, "Chạy campaign"),
        (UsersManage, "Quản lý người dùng"),
        (SettingsManage, "Cài đặt hệ thống"),
        (CredentialsManage, "Quản lý khoá kết nối (API/SMTP/Slack)"),
        (DashboardView, "Xem tổng quan"),
        (TenantsManage, "Quản lý tenant (chỉ host)")
    ];

    public static bool IsKnown(string key) =>
        Catalog.Any(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] TenantAdminPermissions =
    [
        WorkflowsManage, PdfManage, CampaignsManage, UsersManage,
        SettingsManage, CredentialsManage, DashboardView
    ];

    private static readonly string[] TenantUserPermissions =
    [
        WorkflowsManage, PdfManage, DashboardView
    ];

    public static string[] For(string role, bool isHostAdmin) =>
        For(role, isHostAdmin, explicitList: null);

    /// <summary>Effective permissions. Host admin always gets everything
    /// (explicit lists never restrict the platform side). For tenant users an
    /// explicit list wins over the role default; unknown keys and
    /// tenants.manage are filtered out.</summary>
    public static string[] For(string role, bool isHostAdmin,
        IReadOnlyCollection<string>? explicitList)
    {
        if (isHostAdmin) return [.. TenantAdminPermissions, TenantsManage];
        if (explicitList is not null)
            return Catalog.Select(c => c.Key)
                .Where(k => k != TenantsManage &&
                            explicitList.Contains(k, StringComparer.OrdinalIgnoreCase))
                .ToArray();
        return role == RoleAdmin ? TenantAdminPermissions : TenantUserPermissions;
    }

    /// <summary>Parse AppUser.PermissionsJson; null/invalid JSON = role default.</summary>
    public static string[]? ParseExplicit(string? permissionsJson)
    {
        if (string.IsNullOrWhiteSpace(permissionsJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<string[]>(permissionsJson)?
                .Where(IsKnown).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (JsonException) { return null; }
    }

    public static string? SerializeExplicit(IReadOnlyCollection<string>? explicitList) =>
        explicitList is null ? null : JsonSerializer.Serialize(explicitList);
}
