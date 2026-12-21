namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// ASP.NET Zero-style permission model (pattern only, no framework):
/// host admin (platform side) manages tenants; each tenant has Admin/User
/// roles; permissions are per Studio feature. Admin gets every tenant
/// permission, User a limited set, host admin additionally tenants.manage.
/// </summary>
public static class Permissions
{
    public const string WorkflowsManage = "workflows.manage";
    public const string PdfManage = "pdf.manage";
    public const string CampaignsManage = "campaigns.manage";
    public const string UsersManage = "users.manage";
    public const string SettingsManage = "settings.manage";
    public const string TenantsManage = "tenants.manage";
    public const string DashboardView = "dashboard.view";

    public const string RoleAdmin = "Admin";
    public const string RoleUser = "User";

    private static readonly string[] TenantAdminPermissions =
    [
        WorkflowsManage, PdfManage, CampaignsManage, UsersManage,
        SettingsManage, DashboardView
    ];

    private static readonly string[] TenantUserPermissions =
    [
        WorkflowsManage, PdfManage, DashboardView
    ];

    public static string[] For(string role, bool isHostAdmin)
    {
        if (isHostAdmin) return [.. TenantAdminPermissions, TenantsManage];
        return role == RoleAdmin ? TenantAdminPermissions : TenantUserPermissions;
    }
}
