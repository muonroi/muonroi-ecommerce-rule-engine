using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Core.Abstractions.SecurityTesting;
using MuonroiRuleEngine.Api.Services;

namespace MuonroiRuleEngine.Api.Security;

/// <summary>
/// Muonroi Security Testing endpoint declarations (OSS gate MSEC001): every
/// controller action is explicitly classified here as either intentionally
/// public (<see cref="MPublicEndpointAttribute"/> with a mandatory reason) or
/// auth-required (<see cref="AuthorizePermissionAttribute"/> naming the
/// permission the action enforces).
///
/// Why a convention instead of attributes on 14 controllers: this app's auth
/// is enforced in-action (fresh DB session check via UserAuthService, the
/// ApiKey mutation middleware in Program.cs, AgentApiKey guard, webhook
/// secret) rather than by [Authorize] policies, so the declaration is
/// metadata that must stay in one auditable table next to the enforcement
/// description. The convention stamps the attribute objects into endpoint
/// metadata, which is exactly what Muonroi.SecurityTesting's
/// ApiAnatomyScanner reads.
///
/// Fail-closed: an action missing from the table gets NO declaration, so
/// MSEC001 fails in CI until a human classifies the new endpoint.
///
/// Honest classification notes:
///  - "Public-seed read" endpoints are anonymous ONLY for the public seeded
///    tenants (default / fashion-shop); TenantScope returns 401 for any
///    private/guest tenant and pins signed-in users to their own tenant.
///    They are declared public because the anonymous demo landing/Studio
///    reads them, and the reason records the tenant-scope guard.
///  - Mutation endpoints declared auth-required rely on the Program.cs
///    mutation gate, which is active when ApiKey is configured or
///    Auth:RequireUserForMutations=true (production/demo deployment sets
///    ApiKey). Zero-setup local runs without either stay open by design.
/// </summary>
public sealed class SecurityEndpointDeclarations : IApplicationModelConvention
{
    private const string PublicSeedRead =
        "Anonymous read of public seeded demo tenants only (default/fashion-shop); " +
        "TenantScope 401s private/guest tenants and pins sessions to their own tenant.";
    private const string PublicDemo =
        "Intentionally public demo surface (landing/pricing/simulate); no private tenant data, " +
        "tenant-scoped where a tenant is involved.";
    private const string PublicCatalog =
        "Public catalog/contract metadata for the landing page and UI engine; no tenant data.";
    private const string PublicAuthEntry =
        "Authentication entry point (register/login/guest trial/logout); credential checks inside.";
    private const string PublicWebhook =
        "Webhook receiver: unguessable workflow key + optional HMAC signature " +
        "(X-Muonroi-Signature/Timestamp, replay-rejected) or legacy constant-time " +
        "X-Webhook-Secret check inside.";
    private const string PublicApiKeyProbe =
        "ApiKey probe: returns only configured/valid booleans for the presented " +
        "X-Api-Key (constant-time compare); no key material or tenant data.";
    private const string PublicBilling =
        "Public pricing-plan catalog for the landing page; no tenant data.";
    private const string PublicPaymentStub =
        "Payment webhook stub (future chuyển khoản/VNPay/MoMo rails): records " +
        "event type only, never mutates subscriptions; signature verification " +
        "required before a real payment adapter is enabled.";

    /// <summary>Permission key for the Agent API (X-Api-Key = AgentApiKey).</summary>
    public const string AgentApiKeyPermission = "agent.api-key";

    // Key: "METHOD route-template" (lowercase, no leading slash).
    // Value: null = public (reason in PublicReasons), else required permission.
    private static readonly Dictionary<string, string?> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        // ── Pricing / PDF (public demo) ────────────────────────────────
        ["POST api/pricing/quote"] = null,
        ["POST api/orders/evaluate"] = null,
        ["POST api/pdf/invoice"] = null,
        ["POST api/pdf/quotation"] = null,
        ["POST api/pdf/decision-report"] = null,

        // ── Auth entry points ──────────────────────────────────────────
        ["POST api/auth/register"] = null,
        ["POST api/auth/login"] = null,
        ["POST api/auth/guest"] = null,
        ["POST api/auth/logout"] = null,
        ["GET api/auth/me"] = Permissions.DashboardView,

        // ── Admin: rules / executions / decision tables ────────────────
        ["GET api/rules/catalog"] = null,
        ["GET api/executions"] = null,
        ["GET api/executions/{id:guid}"] = null,
        ["GET api/rule-definitions"] = null,
        ["GET api/rule-definitions/{code}/versions"] = null,
        ["POST api/rule-definitions"] = Permissions.SettingsManage,
        ["DELETE api/rule-definitions/{code}"] = Permissions.SettingsManage,
        ["GET api/decision-tables"] = null,
        ["PUT api/decision-tables/{tableId}"] = Permissions.SettingsManage,
        ["POST api/decision-tables/{tableId}/execute"] = null,

        // ── SaaS admin (host / tenant admin) ───────────────────────────
        ["GET api/admin/tenants"] = Permissions.TenantsManage,
        ["POST api/admin/tenants"] = Permissions.TenantsManage,
        ["PATCH api/admin/tenants/{tenantId}"] = Permissions.TenantsManage,
        ["POST api/admin/tenants/{tenantId}/suspend"] = Permissions.TenantsManage,
        ["POST api/admin/tenants/{tenantId}/activate"] = Permissions.TenantsManage,
        ["GET api/admin/users"] = Permissions.UsersManage,
        ["POST api/admin/users"] = Permissions.UsersManage,
        ["PATCH api/admin/users/{id:int}"] = Permissions.UsersManage,
        ["POST api/admin/users/{id:int}/suspend"] = Permissions.UsersManage,
        ["POST api/admin/users/{id:int}/activate"] = Permissions.UsersManage,
        ["POST api/admin/users/{id:int}/reset-password"] = Permissions.UsersManage,
        ["GET api/admin/audit"] = Permissions.UsersManage,
        ["POST api/admin/impersonate"] = Permissions.TenantsManage,
        // Stop-impersonation: any fresh session, but only acts when the
        // session carries an impersonator claim (host-issued).
        ["POST api/admin/impersonate/stop"] = Permissions.DashboardView,
        ["POST api/admin/demo/reset"] = Permissions.TenantsManage,
        ["GET api/admin/dashboard"] = Permissions.DashboardView,
        ["GET api/admin/org-units"] = Permissions.UsersManage,
        ["POST api/admin/org-units"] = Permissions.UsersManage,
        ["PATCH api/admin/org-units/{id:int}"] = Permissions.UsersManage,
        ["DELETE api/admin/org-units/{id:int}"] = Permissions.UsersManage,

        // ── Agent API (AgentApiKey guard on every action) ──────────────
        ["GET api/agent/manifest"] = AgentApiKeyPermission,
        ["POST api/agent/workflows/validate"] = AgentApiKeyPermission,
        ["POST api/agent/workflows"] = AgentApiKeyPermission,
        ["GET api/agent/workflows"] = AgentApiKeyPermission,
        ["GET api/agent/workflows/{id:int}"] = AgentApiKeyPermission,
        ["POST api/agent/workflows/{id:int}/simulate"] = AgentApiKeyPermission,
        ["POST api/agent/workflows/{id:int}/run"] = AgentApiKeyPermission,
        ["GET api/agent/runs/{id:guid}"] = AgentApiKeyPermission,

        // ── Automation: webhook, runs, AI builder, logs ────────────────
        ["POST api/hooks/{workflowKey}"] = null,
        ["GET api/studio/runs"] = null,
        ["GET api/studio/runs/{id:guid}"] = null,
        ["POST api/studio/runs/manual"] = Permissions.WorkflowsManage,
        ["GET api/studio/ai/status"] = null,
        ["POST api/studio/ai/build-workflow"] = Permissions.WorkflowsManage,
        ["GET api/studio/logs"] = Permissions.SettingsManage,
        ["GET api/studio/logs/export"] = Permissions.SettingsManage,
        ["GET api/studio/api-key/status"] = null,

        // ── Billing ────────────────────────────────────────────────────
        ["GET api/billing/plans"] = null,
        ["GET api/billing/me"] = Permissions.DashboardView,
        ["POST api/billing/checkout"] = Permissions.BillingManage,
        ["POST api/billing/change-plan"] = Permissions.BillingManage,
        ["POST api/billing/cancel-renewal"] = Permissions.BillingManage,
        ["GET api/api-keys"] = Permissions.CredentialsManage,
        ["POST api/api-keys"] = Permissions.CredentialsManage,
        ["DELETE api/api-keys/{id:int}"] = Permissions.CredentialsManage,
        ["GET api/org-units"] = Permissions.UsersManage,
        ["POST api/org-units"] = Permissions.UsersManage,
        ["DELETE api/org-units/{id:int}"] = Permissions.UsersManage,
        ["POST api/billing/cancel"] = Permissions.BillingManage,
        ["POST api/billing/webhook/payment"] = null,
        ["POST api/billing/webhook/stripe"] = null, // legacy alias of webhook/payment
        ["GET api/billing/host/overview"] = Permissions.TenantsManage,

        // ── Credentials vault ──────────────────────────────────────────
        ["GET api/studio/credentials"] = Permissions.CredentialsManage,
        ["POST api/studio/credentials"] = Permissions.CredentialsManage,
        ["DELETE api/studio/credentials/{id:int}"] = Permissions.CredentialsManage,
        ["POST api/studio/credentials/{id:int}/test"] = Permissions.CredentialsManage,

        // ── P1: Excel/CSV data exchange + Zalo/Telegram channels ──────
        // TenantAccess: fresh session pinned to own tenant (host admin may
        // name a tenant) or ApiKey caller; anonymous refused outright.
        ["GET api/data/{entity}/template"] = Permissions.DashboardView,
        ["POST api/data/{entity}/import"] = Permissions.WorkflowsManage,
        ["GET api/data/{entity}/export"] = Permissions.WorkflowsManage,
        ["GET api/notify-channels"] = Permissions.DashboardView,
        ["PUT api/notify-channels/{channel}"] = Permissions.CredentialsManage,
        ["DELETE api/notify-channels/{channel}"] = Permissions.CredentialsManage,
        ["POST api/notify-channels/{channel}/send"] = Permissions.CredentialsManage,
        ["GET api/notify-channels/deliveries"] = Permissions.DashboardView,

        // ── Dynamic CRUD sandbox ───────────────────────────────────────
        ["GET api/dynamic/schemas"] = null,
        ["GET api/dynamic/{entity}"] = null,
        ["POST api/dynamic/{entity}"] = Permissions.WorkflowsManage,
        ["PUT api/dynamic/{entity}/{id:int}"] = Permissions.WorkflowsManage,
        ["DELETE api/dynamic/{entity}/{id:int}"] = Permissions.WorkflowsManage,

        // ── Studio ─────────────────────────────────────────────────────
        ["GET api/studio/workflow-templates"] = null,
        ["GET api/studio/capabilities"] = null,
        ["POST api/studio/workflows/simulate"] = null,
        ["POST api/studio/workflows/simulate-generic"] = null,
        ["POST api/studio/campaigns/simulate"] = null,
        ["POST api/studio/campaigns/run"] = Permissions.CampaignsManage,
        ["GET api/studio/workflows/default"] = null,
        ["GET api/studio/workflows"] = null,
        ["GET api/studio/workflows/{id:int}"] = null,
        ["GET api/studio/workflows/versions"] = null,
        ["POST api/studio/workflows"] = Permissions.WorkflowsManage,
        // Wizard khuyến mãi: preview = public demo tính thử trên đơn mẫu
        // (TenantScope chặn tenant riêng tư); save như lưu quy trình.
        ["POST api/studio/promotion-wizard/preview"] = null,
        // Phân tích tĩnh luật trước xuất bản: read-only, tenant-scoped
        // như preview/simulate; không ghi dữ liệu.
        ["POST api/studio/rule-analysis/workflow"] = null,
        ["POST api/studio/rule-analysis/decision-table"] = null,
        ["POST api/studio/rule-analysis/promotion-wizard"] = null,
        ["POST api/studio/promotion-wizard/save"] = Permissions.WorkflowsManage,
        // P5-A khuyến mãi tự động không mã: xem danh sách như xem quy
        // trình (TenantScope chặn tenant riêng tư); bật/tắt như sửa quy trình.
        ["GET api/studio/promotion-wizard/auto-promotions"] = null,
        ["POST api/studio/promotion-wizard/auto-promotions/{id:int}/toggle"] = Permissions.WorkflowsManage,
        // Golden-set bộ đơn mẫu: read/run are preview-like (no mutation,
        // tenant-scoped); capturing a baseline mutates shop state.
        ["GET api/studio/golden-orders"] = null,
        ["POST api/studio/golden-orders/capture"] = Permissions.WorkflowsManage,
        ["POST api/studio/golden-orders/run"] = null,
        ["POST api/studio/golden-orders/compare-published"] = null,
        ["POST api/studio/workflows/quota-blocked"] = Permissions.WorkflowsManage,
        ["POST api/studio/workflows/{id:int}/duplicate"] = Permissions.WorkflowsManage,
        ["PUT api/studio/workflows/{id:int}/rename"] = Permissions.WorkflowsManage,
        ["DELETE api/studio/workflows/{id:int}"] = Permissions.WorkflowsManage,
        ["GET api/studio/pdf-templates/default"] = null,
        ["GET api/studio/pdf-templates"] = null,
        ["GET api/studio/pdf-templates/{id:int}"] = null,
        ["GET api/studio/pdf-templates/versions"] = null,
        ["POST api/studio/pdf-templates"] = Permissions.PdfManage,
        ["POST api/studio/pdf-templates/render"] = null,
        ["POST api/studio/pdf-templates/preview"] = null,
        ["GET api/studio/pdf-files/{id:guid}"] = Permissions.PdfManage,
        // Order documents (master-detail invoice, Excel/Word export, fillable
        // form): same public-demo classification as pdf-templates/preview —
        // TenantScope pins signed-in users to their own shop.
        ["POST api/studio/pdf-documents/invoice"] = null,
        ["POST api/studio/pdf-documents/invoice/excel"] = null,
        ["POST api/studio/pdf-documents/invoice/word"] = null,
        ["POST api/studio/pdf-documents/form"] = null,
        ["GET api/studio/outbox"] = null,
        ["GET api/license/status"] = null,

        // ── UI contract / activation ───────────────────────────────────
        ["GET api/ui/contract"] = null,
        ["POST api/ui/activation-token"] = Permissions.DashboardView,
        ["GET api/ui/options"] = null,
        ["GET api/ui/activation-status"] = null,

        // ── UI engine catalog ──────────────────────────────────────────
        ["GET api/v1/auth/ui-engine/current"] = null,
        ["GET api/v1/auth/ui-engine/contract-info"] = null,
        ["GET ui-engine/catalog/rules"] = null,
        ["GET api/v1/ui-engine/catalog/rules"] = null,
        ["GET ui-engine/catalog/bindings"] = null,
        ["GET api/v1/ui-engine/catalog/bindings"] = null,
        ["GET ui-engine/catalog/graph"] = null,
        ["GET api/v1/ui-engine/catalog/graph"] = null,

        // ── Rule-engine depth control plane ────────────────────────────
        ["GET api/rule-depth/rulesets"] = null,
        ["POST api/rule-depth/rulesets/publish"] = Permissions.WorkflowsManage,
        ["GET api/rule-depth/rulesets/{workflowName}/versions"] = null,
        ["POST api/rule-depth/rulesets/{workflowName}/versions/{version:int}/decide"] = Permissions.SettingsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/versions/{version:int}/activate"] = Permissions.SettingsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/versions/{version:int}/canary"] = Permissions.SettingsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/versions/{version:int}/canary/promote"] = Permissions.SettingsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/versions/{version:int}/canary/rollback"] = Permissions.SettingsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/execute"] = Permissions.WorkflowsManage,
        ["POST api/rule-depth/shadow-run"] = Permissions.WorkflowsManage,
        ["POST api/rule-depth/rulesets/{workflowName}/proliferate"] = Permissions.WorkflowsManage,
        ["GET api/rule-depth/cep/status"] = null,
        ["POST api/rule-depth/cep/events"] = Permissions.WorkflowsManage,
        ["POST api/rule-depth/authz/evaluate"] = Permissions.DashboardView,
        ["GET api/rule-depth/capabilities"] = null,
    };

    private static string ReasonFor(string key) => key switch
    {
        var k when k.StartsWith("POST api/auth/", StringComparison.OrdinalIgnoreCase) => PublicAuthEntry,
        var k when k.Contains("api/hooks/", StringComparison.OrdinalIgnoreCase) => PublicWebhook,
        "GET api/studio/api-key/status" => PublicApiKeyProbe,
        "POST api/billing/webhook/payment" or "POST api/billing/webhook/stripe" => PublicPaymentStub,
        "GET api/billing/plans" => PublicBilling,
        var k when k.Contains("catalog", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("contract", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("capabilities", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("templates", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("schemas", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("status", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("ui-engine", StringComparison.OrdinalIgnoreCase)
                   || k.Contains("options", StringComparison.OrdinalIgnoreCase) => PublicCatalog,
        var k when k.StartsWith("GET ", StringComparison.OrdinalIgnoreCase) => PublicSeedRead,
        _ => PublicDemo,
    };

    public void Apply(ApplicationModel application)
    {
        foreach (ControllerModel controller in application.Controllers)
        {
            foreach (ActionModel action in controller.Actions)
            {
                foreach (SelectorModel selector in action.Selectors)
                {
                    string? template = CombineTemplate(
                        controller.Selectors.FirstOrDefault()?.AttributeRouteModel?.Template,
                        selector.AttributeRouteModel?.Template);
                    if (template is null) continue;

                    string method = selector.ActionConstraints
                        .OfType<Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint>()
                        .FirstOrDefault()?.HttpMethods.FirstOrDefault() ?? "GET";
                    string key = $"{method} {template.Trim('/')}";

                    if (!Table.TryGetValue(key, out string? permission))
                        continue; // undeclared -> MSEC001 fails closed in CI

                    object declaration = permission is null
                        ? new MPublicEndpointAttribute(ReasonFor(key))
                        : new AuthorizePermissionAttribute(permission);
                    selector.EndpointMetadata.Add(declaration);
                }
            }
        }
    }

    private static string? CombineTemplate(string? controllerTemplate, string? actionTemplate)
    {
        if (string.IsNullOrWhiteSpace(actionTemplate))
            return controllerTemplate;
        if (actionTemplate.StartsWith('/'))
            return actionTemplate;
        if (string.IsNullOrWhiteSpace(controllerTemplate))
            return actionTemplate;
        return $"{controllerTemplate.TrimEnd('/')}/{actionTemplate.TrimStart('/')}";
    }
}
