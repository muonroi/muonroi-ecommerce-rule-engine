using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Muonroi.Governance.License;
using Muonroi.Pdf.Extensions;
using Muonroi.RuleEngine.DecisionTable.Web;
using Muonroi.RuleEngine.Runtime.Web;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging;
using Muonroi.Logging.Abstractions;
using Muonroi.Logging.Ecs;
using Muonroi.Logging.Masking;
using MuonroiRuleEngine.Api.License;
using MuonroiRuleEngine.Api.Logging;
using Muonroi.RuleEngine.Core;
using Muonroi.RuleEngine.DecisionTable;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using MuonroiRuleEngine.Api.Rules;
using MuonroiRuleEngine.Api.Services;
using Muonroi.Billing.Abstractions;
using Muonroi.Quota.Abstractions;
using Muonroi.BackgroundJobs.Abstractions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Muonroi.SignalR.SignalR;
using MuonroiRuleEngine.Api.Hubs;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Behind Render/Fly proxy TLS terminates at the edge; honour X-Forwarded-*
// so Request.Scheme/Host (webhook + studio URLs) are https in production.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
        ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// Muonroi structured logging (IMLog<T>): async queue + masking + ECS JSON
// console lines for Render/host logs. Default providers cleared so output is
// one structured stream, not duplicated plain-text lines. Level via standard
// Logging:LogLevel config / env (Logging__LogLevel__Default=Debug).
builder.Logging.ClearProviders();
builder.Logging.AddMuonroiLogging(
    builder.Configuration.GetValue("Logging:UseAsyncQueue", true));
builder.Logging.AddMuonroiEcsConsole(o =>
{
    o.ServiceName = "muonroi-rule-engine";
    o.ServiceEnvironment = builder.Environment.EnvironmentName;
});
builder.Services.AddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
// In-Studio log viewer ring buffer (last 500 entries, masked).
var logRingBuffer = new LogRingBuffer(capacity: 500);
builder.Services.AddSingleton(logRingBuffer);
builder.Logging.Services.AddSingleton<ILoggerProvider>(sp =>
    new RingBufferLogProvider(logRingBuffer, sp.GetRequiredService<MLogMasker>()));

// Hosting platforms (Fly.io/Render/Railway/...) inject PORT. Bind 0.0.0.0:$PORT
// unless ASPNETCORE_URLS is explicitly configured.
string? port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

// License activation (Muonroi.Governance): material from env/secret files only,
// verified with the real LicenseVerifier. No license => Free/OSS fallback.
LicenseBootstrap.LicenseMaterial licenseMaterial = LicenseBootstrap.Materialize(builder);
LicenseState preVerifiedLicense = LicenseBootstrap.PreVerify(builder);
// Registering governance activates premium feature gates inside Muonroi
// packages, so only enable it with a valid Licensed+ license. Otherwise the
// app must keep running in Free/OSS mode exactly like phase 1.
bool licenseActive = preVerifiedLicense.IsValid &&
                     preVerifiedLicense.TrustedTier >= LicenseTier.Licensed;
if (licenseActive)
    LicenseBootstrap.AddLicenseServices(builder);
else
    builder.Services.AddSingleton(preVerifiedLicense);
builder.Services.AddSingleton(licenseMaterial);
// Licensed .Web surfaces register only with a valid Licensed+ tier AND explicit opt-in.
bool licensedWebEnabled =
    string.Equals(Environment.GetEnvironmentVariable("MUONROI_ENABLE_LICENSED_WEB"), "true",
        StringComparison.OrdinalIgnoreCase)
    && licenseActive;
if (licensedWebEnabled)
{
    builder.Services.AddDecisionTableWeb();
    builder.Services.AddRuleEngineRuntimeWeb(builder.Configuration);
}
// ApiKey scheme protects [Authorize] licensed controllers (401 when no ApiKey set).
builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName, _ => { });
builder.Services.AddAuthorization();

builder.Services.AddControllers();
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new() { Title = "Muonroi E-commerce Pricing Rule Engine", Version = "v1" });
});

// Persistence: EF Core + SQLite (zero-setup). Swap provider/connection string for Postgres in prod.
string connectionString = builder.Configuration.GetConnectionString("AppDb")
    ?? "Data Source=muonroi-rule-engine.db";
// SQLite by default (demo/ephemeral disk). Set ConnectionStrings__AppDb to a Postgres
// connection string ("Host=...;Database=...;Username=...;Password=...") to switch provider.
builder.Services.AddDbContext<AppDbContext>(o =>
{
    if (connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        o.UseNpgsql(connectionString);
    else
        o.UseSqlite(connectionString);
});

// Muonroi Rule Engine: orchestrator + compiled rules + source-generated rules + audit hook,
// discovered by assembly scan (Scrutor). Rules are scoped => ctor injection works.
builder.Services.AddRuleEngine<OrderContext>();
builder.Services.AddRulesFromAssemblies(typeof(Program).Assembly);
// (Adapters are picked up by the assembly scan above.)
// Source-generated rule classes carry a broken Dependencies metadata (IMLog) that makes
// RuleOrchestrator throw; replace them with adapters delegating to the generated logic.
foreach (Type generated in new[] { typeof(LOYALTY_DISCOUNTRule), typeof(SEASONAL_DISCOUNTRule), typeof(FIRST_ORDER_DISCOUNTRule) })
{
    foreach (ServiceDescriptor d in builder.Services
        .Where(d => d.ServiceType == typeof(Muonroi.RuleEngine.Abstractions.IRule<OrderContext>)
                    && d.ImplementationType == generated).ToList())
        builder.Services.Remove(d);
}
builder.Services.AddScoped<TraceCollector>();

// Muonroi Decision Table: FEEL executor + validator + detectors.
// No Postgres/SqlServer connection string => in-memory store registration;
// this app persists tables itself in SQLite and feeds the executor (see PLAN.md).
builder.Services.AddDecisionTableEngine();

// Muonroi PDF engine: HTML -> PDF pipeline, governance policy from PdfConfigs section.
builder.Services.AddPdf(builder.Configuration);

builder.Services.AddScoped<PricingService>();
builder.Services.AddScoped<PdfDocumentService>();
builder.Services.AddScoped<WorkflowSimulationService>();
builder.Services.AddScoped<DynamicWorkflowEngine>();
builder.Services.AddScoped<StudioPdfRenderer>();
// Phase 3 automation: HTTP node (SSRF-guarded, redirects re-validated per hop),
// per-step run history, and the schedule background ticker.
builder.Services.AddHttpClient(HttpNodeExecutor.ClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false
    });
builder.Services.AddScoped<HttpNodeExecutor>();
builder.Services.AddScoped<WorkflowRunService>();
builder.Services.AddScoped<WorkflowSaveService>();
// Realtime Studio (presence + run progress + workflow-saved) via
// Muonroi.SignalR: AddSignalRWithTenant registers ASP.NET SignalR plus the
// building-block TenantHubFilter (MultiTenantConfigs:Enabled defaults true).
// The filter needs ITenantIdResolver + MTokenInfo + ILicenseGuard; adapters
// bridge it to this app's session auth. MultiTenantEnabled stays false so
// the premium MultiTenant feature gate does not block demo presence —
// tenant isolation is enforced by session-derived hub groups instead.
// See docs/REALTIME-FOCUS-BARCODE.md.
builder.Services.AddSingleton<StudioPresenceRegistry>();
builder.Services.AddSingleton<StudioRealtimeNotifier>();
builder.Services.AddSingleton<Muonroi.Tenancy.Abstractions.Interfaces.ITenantIdResolver,
    SessionTenantIdResolver>();
builder.Services.AddSingleton(new Muonroi.Core.Abstractions.Models.Common.MTokenInfo
{
    MultiTenantEnabled = false
});
builder.Services.TryAddSingleton<Muonroi.Governance.License.ILicenseGuard>(
    _ => new FreeModeLicenseGuard(preVerifiedLicense));
builder.Services.AddSignalRWithTenant(builder.Configuration);
builder.Services.Configure<JsonHubProtocolOptions>(options =>
    options.PayloadSerializerOptions.PropertyNamingPolicy =
        System.Text.Json.JsonNamingPolicy.CamelCase);
builder.Services.AddHttpClient(AiWorkflowBuilder.ClientName);
builder.Services.AddScoped<AiWorkflowBuilder>();
// Phase 0/3 UI contract + activation: contract payload is cached per process
// (stable ETag); activation signing key/ephemeral fallback lives in the service.
builder.Services.AddSingleton<UiContractService>();
builder.Services.AddSingleton<UiActivationTokenService>();
builder.Services.AddSingleton<UserAuthService>();
// Credentials vault + real email/Slack (docs/CREDENTIALS-VAULT.md):
// Muonroi.Secrets resolves named secrets from configuration (Vault:Key,
// {{env:}} fallbacks); Muonroi.Integration.Connectors provides the SMTP /
// Slack connectors behind INotificationSender; the vault implements
// Muonroi's IConnectorCredentialStore contract.
builder.Services.AddSingleton<Muonroi.Secrets.Secrets.ISecretProvider,
    Muonroi.Secrets.Secrets.ConfigurationSecretProvider>();
builder.Services.AddSingleton<VaultCrypto>();
builder.Services.AddScoped<CredentialVaultService>();
builder.Services.AddScoped<Muonroi.Integration.Abstractions.IConnectorCredentialStore>(
    sp => sp.GetRequiredService<CredentialVaultService>());
Muonroi.Integration.Connectors.Registration.ConnectorRegistration
    .AddMBuiltInConnectors(builder.Services);
builder.Services.AddSingleton<INotificationSender, MuonroiConnectorNotificationSender>();
builder.Services.AddHostedService<WorkflowSchedulerService>();
// SaaS batch: demo-session isolation + billing/quota + org units.
// Building-block seams: Muonroi.Quota (store/tracker/presets),
// Muonroi.Billing record-only provider + usage aggregator, and
// Muonroi.BackgroundJobs Quartz provider for the TTL cleanup recurring job.
// Not AddTenantQuotaManagement(): the store is decorated so unknown
// tenants do not fall back to Free engine throttling (see
// AppTenantQuotaStore). Tracker/aggregator seams stay building-block.
builder.Services.AddSingleton<InMemoryTenantQuotaStore>();
builder.Services.AddSingleton<ITenantQuotaStore, AppTenantQuotaStore>();
builder.Services.AddScoped<ITenantQuotaTracker, InMemoryTenantQuotaTracker>();
builder.Services.AddRecordOnlyBilling();
builder.Services.AddScoped<BillingService>();
builder.Services.AddScoped<DemoSessionService>();
builder.Services.AddSingleton<TenantScope>();
builder.Services.AddTransient<DemoSessionCleanupJob>();
// Tests set Schedule:Enabled=false (same switch as the workflow ticker):
// many WebApplicationFactory hosts in one process cannot each own a Quartz
// scheduler with the same name. Startup + on-guest-creation sweeps still run.
bool cleanupSchedulerEnabled =
    builder.Configuration.GetValue("Schedule:Enabled", true);
if (cleanupSchedulerEnabled &&
    string.IsNullOrWhiteSpace(builder.Configuration["BackgroundJobConfigs:JobType"]))
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["BackgroundJobConfigs:JobType"] = "Quartz"
    });
}
// The Quartz provider self-registers via a module initializer, which only
// runs once its assembly is loaded — with no direct type reference the
// runtime never loads it and AddBackgroundJobs throws "no provider
// registered". Touch a provider type to force the load (upstream friction:
// see docs/BILLING-DEMO-SESSIONS-ORG.md).
if (cleanupSchedulerEnabled)
{
    _ = typeof(Muonroi.BackgroundJobs.Quartz.Quartz.QuartzJobScheduler).Assembly;
    builder.Services.AddBackgroundJobs(builder.Configuration);
}

WebApplication app = builder.Build();

// Seed demo tenants/promotions/decision tables (idempotent).
using (IServiceScope scope = app.Services.CreateScope())
{
    AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await SeedData.SeedAsync(db);
    // Sweep guest workspaces that expired while the app was down.
    await DemoSessionService.CleanupExpiredAsync(db, DateTime.UtcNow);
    // Shop editions are host-assigned via the admin API and must survive
    // restarts; the dashboard falls back to the license tier for Free shops.
    var startupLog = scope.ServiceProvider.GetRequiredService<IMLog<Program>>();
    startupLog.Info(
        "Muonroi Rule Engine started: version {Version}, environment {Environment}, " +
        "license tier {LicenseTier} (valid {LicenseValid}), database {DatabaseProvider}",
        typeof(Program).Assembly.GetName().Version?.ToString() ?? "dev",
        app.Environment.EnvironmentName,
        preVerifiedLicense.TrustedTier.ToString(), preVerifiedLicense.IsValid,
        db.Database.ProviderName ?? "unknown");
}

// Demo-session TTL sweep every 10 minutes via Muonroi.BackgroundJobs
// (Quartz in-memory). Guest workspaces idle >2h are deleted wholesale.
try
{
    if (!cleanupSchedulerEnabled) throw new InvalidOperationException(
        "cleanup scheduler disabled by Schedule:Enabled=false");
    // IBackgroundJobScheduler is registered scoped by the Quartz provider,
    // so resolve it inside a scope (root resolution throws in Development).
    using IServiceScope jobScope = app.Services.CreateScope();
    var jobScheduler = jobScope.ServiceProvider
        .GetRequiredService<Muonroi.BackgroundJobs.Abstractions.IBackgroundJobScheduler>();
    jobScheduler.AddOrUpdateRecurring<DemoSessionCleanupJob>(
        "demo-session-ttl-cleanup", job => job.CleanupAsync(), "0 0/10 * * * ?");
}
catch (Exception ex)
{
    app.Services.GetRequiredService<IMLog<Program>>().Warn(
        "Could not schedule demo-session TTL cleanup job: {Message}", ex.Message);
}

app.UseForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
// Ambient tenant context (Muonroi.Tenancy.Core): publish the signed-in
// user's tenant into TenantContext.CurrentTenantId so building-block
// packages that read the ambient tenant (connector persistence, tenancy
// query filters) compose with this app. The package's own
// TenantResolutionMiddleware is not used: it 401s requests without a
// tenant claim, which would break the demo's public endpoints; the session
// tenant is authoritative here and request tenantId params stay explicit.
// See docs/BUILDING-BLOCK-ADOPTION.md.
{
    UserAuthService tenantAuth = app.Services.GetRequiredService<UserAuthService>();
    app.Use(async (context, next) =>
    {
        UserAuthService.SessionUser? session = tenantAuth.Resolve(context);
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId =
            session is { IsHostAdmin: false } ? session.TenantId : null;
        try { await next(); }
        finally { Muonroi.Tenancy.Core.TenantContext.CurrentTenantId = null; }
    });
}
app.UseCors();
app.UseSwagger();
app.UseSwaggerUI();

// Protection for admin/mutating endpoints: signed-in user session OR ApiKey.
// Gate on when ApiKey configured or Auth:RequireUserForMutations=true; off by
// default for zero-setup local runs. Pricing/PDF/simulate stay public;
// webhook + Agent API keep their own auth. See README auth boundary.
// set ApiKey (env: ApiKey=...) when hosting publicly. Pricing/PDF stay open
// so the demo UI works; protect them too if you expose real data.
string? apiKey = builder.Configuration["ApiKey"];
bool requireUserForMutations =
    builder.Configuration.GetValue("Auth:RequireUserForMutations", false);
if (!string.IsNullOrWhiteSpace(apiKey) || requireUserForMutations)
{
    UserAuthService userAuth = app.Services.GetRequiredService<UserAuthService>();
    app.Use(async (context, next) =>
    {
        string path = context.Request.Path.Value ?? "";
        bool isAdminMutation =
            (context.Request.Path.StartsWithSegments("/api/rule-definitions") &&
             context.Request.Method is "POST" or "DELETE") ||
            (context.Request.Path.StartsWithSegments("/api/decision-tables") &&
             context.Request.Method is "PUT") ||
            // Studio saves / campaign run / dynamic CRUD mutations (not simulate/preview)
            (path.Equals("/api/studio/workflows", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "POST") ||
            (path.Equals("/api/studio/pdf-templates", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "POST") ||
            (path.Equals("/api/studio/campaigns/run", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "POST") ||
            // Phase 3: manual real run + workflow duplicate/rename/delete.
            // (Webhook POST /api/hooks/* stays open by design: token + optional secret.
            //  Agent API /api/agent/* has its own AgentApiKey auth, never open.)
            (path.Equals("/api/studio/runs/manual", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "POST") ||
            (path.Equals("/api/studio/ai/build-workflow", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "POST") ||
            (path.Equals("/api/studio/logs", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Method is "GET") ||
            (context.Request.Path.StartsWithSegments("/api/studio/workflows") &&
             context.Request.Method is "DELETE" or "PUT") ||
            (path.Contains("/duplicate", StringComparison.OrdinalIgnoreCase) &&
             context.Request.Path.StartsWithSegments("/api/studio/workflows") &&
             context.Request.Method is "POST") ||
            (context.Request.Path.StartsWithSegments("/api/dynamic") &&
             context.Request.Method is "POST" or "PUT" or "DELETE");
        bool apiKeyOk = !string.IsNullOrWhiteSpace(apiKey) &&
            string.Equals(context.Request.Headers["X-Api-Key"], apiKey, StringComparison.Ordinal);
        if (isAdminMutation && !apiKeyOk)
        {
            // Fresh DB check: role/permission changes and suspensions apply
            // immediately to already-issued session tokens.
            using IServiceScope scope = context.RequestServices.CreateScope();
            AppDbContext gateDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            UserAuthService.FreshSession fresh =
                await userAuth.ResolveFreshAsync(gateDb, context, context.RequestAborted);
            if (!fresh.Ok)
            {
                context.Response.StatusCode = fresh.Status;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = fresh.Status == StatusCodes.Status401Unauthorized
                        ? "Bạn cần đăng nhập (hoặc gửi khoá ApiKey) để thực hiện thao tác này. " +
                          "Hãy đăng nhập ở Muonroi Studio — có sẵn tài khoản demo để thử ngay."
                        : fresh.Error
                });
                return;
            }
            UserAuthService.SessionUser sessionUser = fresh.User!;
            // Role/permission check per Studio feature (Admin: all;
            // User: workflows/pdf only — campaigns/users/settings are Admin).
            string requiredPermission =
                path.Equals("/api/studio/campaigns/run", StringComparison.OrdinalIgnoreCase)
                    ? Permissions.CampaignsManage
                : path.Equals("/api/studio/pdf-templates", StringComparison.OrdinalIgnoreCase)
                    ? Permissions.PdfManage
                : path.Equals("/api/studio/logs", StringComparison.OrdinalIgnoreCase)
                    ? Permissions.SettingsManage
                    : Permissions.WorkflowsManage;
            if (!sessionUser.Has(requiredPermission))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = $"Tài khoản của bạn chưa có quyền {requiredPermission}. " +
                            "Hãy nhờ quản trị shop (Admin) thực hiện hoặc cấp quyền."
                });
                return;
            }
        }
        await next();
    });
}

app.UseAuthentication();
app.UseAuthorization();
app.UseDefaultFiles();
// Studio assets are unversioned ES modules; force revalidation so a new
// deploy never mixes new HTML with stale cached JS (Cloudflare/browser
// otherwise cache .js/.css for hours and init breaks on missing ids).
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var ext = Path.GetExtension(ctx.File.Name).ToLowerInvariant();
        if (ext is ".html" or ".js" or ".css")
            ctx.Context.Response.Headers.CacheControl = "no-cache";
    }
});
if (licensedWebEnabled)
    app.MapRuleEngineRuntimeWeb(); // maps controllers + tracing + SignalR hub
else
    app.MapControllers();
app.MapHub<StudioHub>("/hubs/studio");
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "muonroi-rule-engine" }));
app.MapGet("/api/info", () => Results.Ok(new
{
    service = "Muonroi E-commerce Pricing Rule Engine",
    swagger = "/swagger",
    health = "/health",
    catalog = "/api/rules/catalog",
    studio = "/studio.html",
    agentManifest = "/api/agent/manifest",
    licenseStatus = "/api/license/status",
    uiContract = "/api/ui/contract",
    uiActivationStatus = "/api/ui/activation-status",
    auth = "/api/auth/login"
}));

await app.RunAsync();

/// <summary>Exposed for WebApplicationFactory integration tests.</summary>
public partial class Program;
