using Microsoft.AspNetCore.Mvc;
using Muonroi.RuleEngine.Abstractions;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Controllers;

/// <summary>
/// Muonroi UI Engine contract surface (OSS manifest/catalog shapes, schema mui.engine.v2).
/// The OSS @muonroi/ui-engine-core runtime is a manifest contract + headless runtime:
/// it resolves screens/actions/dataSources and render plans, but ships no widgets.
/// This controller emits that contract so the built-in UI (and later the licensed
/// rule-components bundle: flow designer, decision-table widget, trace viewer)
/// can plug in via componentRegistry.bundleUrl without screen/layout rework.
/// Commercial components are NOT depended on here; entries that need them are
/// declared with requiredTier = "Licensed".
/// </summary>
[ApiController]
public sealed class UiEngineController(IEnumerable<IRule<OrderContext>> rules) : ControllerBase
{
    private object[] RuleDescriptors() => rules
        .OrderBy(r => r.Order).ThenBy(r => r.Code)
        .Select(r => (object)new
        {
            code = r.Code,
            name = r.Name,
            order = r.Order,
            dependsOn = r.DependsOn,
            hookPoint = r.HookPoint.ToString(),
            ruleType = r.Type.ToString(),
            source = r.GetType().Name.Contains("Adapter") ? "source-generated" : "compiled"
        }).ToArray();

    [HttpGet("/api/v1/auth/ui-engine/current")]
    public IActionResult Manifest([FromQuery] string tenantId = "default") => Ok(new
    {
        schema = "mui.engine.v2",
        appId = "muonroi-ecommerce-rule-engine",
        tenantId,
        licenseTier = "Free",
        authProfile = new { tokenSource = "none", tenantHeaderKey = "X-Tenant-Id" },
        navigationGroups = new[]
        {
            new { key = "pricing", label = "Pricing", order = 1 },
            new { key = "rules", label = "Rules", order = 2 },
            new { key = "studio", label = "Studio", order = 3 }
        },
        screens = new object[]
        {
            new
            {
                key = "playground", route = "/", navigationGroup = "pricing", order = 1,
                layout = new { template = "single", areas = new[] { "main" } },
                components = new object[]
                {
                    new { componentType = "pricing-playground", slot = "main", order = 1, props = new Dictionary<string, string>() },
                    new { componentType = "rule-result-panel", slot = "main", order = 2, props = new Dictionary<string, string>() },
                    new { componentType = "rule-trace-viewer", slot = "main", order = 3, props = new Dictionary<string, string>() }
                }
            },
            new
            {
                key = "decision-tables", route = "/#decision-tables", navigationGroup = "rules", order = 2,
                layout = new { template = "single", areas = new[] { "main" } },
                components = new object[]
                {
                    new { componentType = "decision-table", slot = "main", order = 1, props = new Dictionary<string, string> { ["api-base"] = "/api/decision-tables" } }
                }
            },
            new
            {
                key = "workflow-studio", route = "/studio.html", navigationGroup = "studio", order = 4,
                layout = new { template = "single", areas = new[] { "main" } },
                components = new object[]
                {
                    new { componentType = "workflow-canvas", slot = "main", order = 1, props = new Dictionary<string, string> { ["api-base"] = "/api/studio" } },
                    new { componentType = "rule-flow-designer", slot = "main", order = 2, props = new Dictionary<string, string>() }
                }
            },
            new
            {
                key = "pdf-studio", route = "/studio.html#pdf", navigationGroup = "studio", order = 5,
                layout = new { template = "single", areas = new[] { "main" } },
                components = new object[]
                {
                    new { componentType = "pdf-designer", slot = "main", order = 1, props = new Dictionary<string, string> { ["api-base"] = "/api/studio/pdf-templates" } }
                }
            },
            new
            {
                key = "catalog", route = "/#catalog", navigationGroup = "rules", order = 3,
                layout = new { template = "single", areas = new[] { "main" } },
                components = new object[]
                {
                    new { componentType = "rule-catalog", slot = "main", order = 1, props = new Dictionary<string, string>() },
                    new { componentType = "execution-history", slot = "main", order = 2, props = new Dictionary<string, string>() }
                }
            }
        },
        actions = new object[]
        {
            new { key = "evaluate-order", label = "Evaluate order", endpointPath = "/api/orders/evaluate", httpMethod = "POST" },
            new { key = "download-invoice", label = "Invoice PDF", endpointPath = "/api/pdf/invoice", httpMethod = "POST" },
            new { key = "download-quotation", label = "Quotation PDF", endpointPath = "/api/pdf/quotation", httpMethod = "POST" },
            new { key = "download-decision-report", label = "Decision report PDF", endpointPath = "/api/pdf/decision-report", httpMethod = "POST" },
            new { key = "simulate-workflow", label = "Simulate workflow", endpointPath = "/api/studio/workflows/simulate", httpMethod = "POST" },
            new { key = "run-campaign", label = "Run campaign", endpointPath = "/api/studio/campaigns/run", httpMethod = "POST" },
            new { key = "preview-pdf-template", label = "Preview PDF template", endpointPath = "/api/studio/pdf-templates/preview", httpMethod = "POST" }
        },
        dataSources = new object[]
        {
            new { key = "rule-catalog", endpointPath = "/api/rules/catalog", httpMethod = "GET" },
            new { key = "decision-tables", endpointPath = "/api/decision-tables", httpMethod = "GET" },
            new { key = "executions", endpointPath = "/api/executions", httpMethod = "GET" }
        },
        ruleBindings = new object[]
        {
            new
            {
                endpointPath = "/api/orders/evaluate",
                workflow = "ecommerce-pricing",
                rules = rules.OrderBy(r => r.Order).Select(r => r.Code).ToArray()
            }
        },
        componentRegistry = new object[]
        {
            // OSS / own widgets shipped in wwwroot today.
            new { componentType = "pricing-playground", customElementTag = (string?)null, bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Free" },
            new { componentType = "rule-catalog", customElementTag = (string?)null, bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Free" },
            new { componentType = "execution-history", customElementTag = (string?)null, bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Free" },
            // Own OSS Studio widgets (phase 2); licensed components swap in via bundleUrl + activation JWT.
            new { componentType = "workflow-canvas", customElementTag = (string?)null, bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Free" },
            new { componentType = "pdf-designer", customElementTag = (string?)null, bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Free" },
            // Commercial @muonroi/ui-engine-rule-components swap-ins (license + activationProof required).
            new { componentType = "decision-table", customElementTag = (string?)"mu-decision-table", bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Licensed" },
            new { componentType = "rule-trace-viewer", customElementTag = (string?)"mu-rule-trace-viewer", bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Licensed" },
            new { componentType = "rule-result-panel", customElementTag = (string?)"mu-rule-result-panel", bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Licensed" },
            new { componentType = "rule-flow-designer", customElementTag = (string?)"mu-rule-flow-designer", bundleUrl = (string?)null, cssUrl = (string?)null, requiredTier = "Licensed" }
        },
        capabilities = new[] { "pricing", "decision-tables", "pdf", "execution-history", "workflow-studio", "pdf-designer", "dynamic-crud", "campaign", "license-status" }
    });

    [HttpGet("/api/v1/auth/ui-engine/contract-info")]
    public IActionResult ContractInfo() => Ok(new
    {
        schema = "mui.engine.v2",
        appId = "muonroi-ecommerce-rule-engine",
        apiBaseUrl = "/api",
        manifestPath = "/api/v1/auth/ui-engine/current",
        catalogBasePath = "/ui-engine/catalog",
        commercialComponents = "not-licensed: decision-table/trace/flow widgets use own OSS implementation"
    });

    [HttpGet("/ui-engine/catalog/rules")]
    [HttpGet("/api/v1/ui-engine/catalog/rules")]
    public IActionResult CatalogRules() => Ok(RuleDescriptors());

    [HttpGet("/ui-engine/catalog/bindings")]
    [HttpGet("/api/v1/ui-engine/catalog/bindings")]
    public IActionResult CatalogBindings() => Ok(new object[]
    {
        new
        {
            endpointPath = "/api/orders/evaluate",
            workflow = "ecommerce-pricing",
            rules = rules.OrderBy(r => r.Order).Select(r => r.Code).ToArray()
        },
        new
        {
            endpointPath = "/api/pricing/quote",
            workflow = "ecommerce-pricing",
            rules = rules.OrderBy(r => r.Order).Select(r => r.Code).ToArray()
        }
    });

    [HttpGet("/ui-engine/catalog/graph")]
    [HttpGet("/api/v1/ui-engine/catalog/graph")]
    public IActionResult CatalogGraph()
    {
        var ordered = rules.OrderBy(r => r.Order).ThenBy(r => r.Code).ToList();
        return Ok(new
        {
            workflow = "ecommerce-pricing",
            nodes = ordered.Select(r => new
            {
                id = r.Code,
                label = r.Name,
                order = r.Order,
                hookPoint = r.HookPoint.ToString(),
                ruleType = r.Type.ToString(),
                metadata = new Dictionary<string, string>
                {
                    ["source"] = r.GetType().Name.Contains("Adapter") ? "source-generated" : "compiled"
                }
            }).ToArray(),
            edges = ordered
                .SelectMany(r => r.DependsOn.Select(dep => new { from = dep, to = r.Code, kind = "dependsOn" }))
                .ToArray()
        });
    }
}
