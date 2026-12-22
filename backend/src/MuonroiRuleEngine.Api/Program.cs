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
using Muonroi.AuthZ.Authorization;
using Muonroi.AuthZ.Extensions;
using Muonroi.Caching.Abstractions.Distributed;
using Muonroi.Caching.Memory.MultiLevel;
using Muonroi.Caching.Redis.Redis;
using Muonroi.Core.Abstractions.Configuration;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Abstractions.Rules;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.DecisionTable.Stores;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.Templating.Scriban;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Behind the reverse proxy TLS terminates at the edge; honour X-Forwarded-*
// so Request.Scheme/Host (webhook + studio URLs) are https in production.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
        ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// Muonroi structured logging (IMLog<T>): async queue + masking + ECS JSON
// console lines for host logs. Default providers cleared so output is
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
// P7-B durable Nhật ký: log entries are batch-persisted to SystemLogs
// (tenant-tagged, masked) and the viewer reads only the database, so a
// restart no longer wipes the system log (was a 500-entry ring buffer).
builder.Services.AddSingleton<DurableLogWriter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DurableLogWriter>());
builder.Logging.Services.AddSingleton<ILoggerProvider>(sp =>
    new RingBufferLogProvider(sp.GetRequiredService<MLogMasker>(),
        sp.GetRequiredService<DurableLogWriter>()));

// Hosting platforms may inject PORT. Bind 0.0.0.0:$PORT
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
// ── Rule-engine depth (docs/RULE-ENGINE-DEPTH-PLAN.md) ──────────────────
// Dynamic ruleset Runtime: signed file store + hot-reload cache + change
// notifier. Registered BEFORE the licensed .Web surfaces (Runtime.Web calls
// AddRuleEngineStore again internally; its TryAdd registrations keep ours).
// Signing key derives from server config only (never committed/printed).
{
    string signingSeed = builder.Configuration["RuleStore:SigningKey"]
        ?? builder.Configuration["ApiKey"]
        ?? "muonroi-demo-ruleset-signing-seed";
    byte[] signingKey = System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(signingSeed));
    builder.Services.AddSingleton<IRuleSetSigner>(new HmacSha256RuleSetSigner(signingKey));
    // Dry-run context registry: "facts" = dictionary context (Studio record).
    builder.Services.AddSingleton(sp =>
    {
        var registry = new MRuleContextJsonRegistry(
            sp.GetService<Muonroi.Core.Abstractions.Ecosystem.IMEcosystemRegistry>());
        registry.AddRuleContext<Dictionary<string, object?>>("facts");
        return registry;
    });
    string rulesetRoot = builder.Configuration["RuleStore:RootPath"]
        ?? (Directory.Exists("/data")
            ? "/data/rulesets"
            : Path.Combine(AppContext.BaseDirectory, "rulesets"));
    builder.Services.AddRuleEngineStore(builder.Configuration,
        configure: options =>
        {
            options.RootPath = rulesetRoot;
            options.UseContentRoot = false;
            options.RequireSignature = true;
            options.EnableRuntimeCache = true;
        },
        configureControlPlane: options =>
        {
            options.EnableCanary = true;
            options.NotifyOnStateChange = true;
        });
    // Canary routing for RulesEngineService (DB-backed adapter; the package
    // implementation needs the Postgres RuleEngineDbContext).
    builder.Services.AddScoped<ICanaryRolloutService, DbCanaryRolloutService>();
    // Scriban template engine backs the Liquid runtime adapter.
    builder.Services.AddScribanTemplating();
    // Caching: multi-level memory always; Redis IMCacheService when enabled
    // in config AND license active (AddRedis throws without Licensed+ proof).
    // Otherwise the in-memory IMCacheService adapter keeps AuthZ working
    // (upstream: Redis is the only IMCacheService implementation).
    builder.Services.AddMultiLevelCaching(builder.Configuration);
    // RedisCacheService requires ITenantContext; AddRedis doesn't register it.
    builder.Services.AddSingleton<Muonroi.Tenancy.Abstractions.ITenantContext,
        AmbientTenantContext>();
    var redisConfigs = new RedisConfigs();
    builder.Configuration.GetSection(RedisConfigs.DefaultSectionName).Bind(redisConfigs);
    bool redisEnabled = redisConfigs.Enable && licenseActive &&
                        !string.IsNullOrWhiteSpace(redisConfigs.Host);
    if (redisEnabled)
    {
        redisConfigs.AbortOnConnectFail = false;
        if (string.IsNullOrWhiteSpace(redisConfigs.KeyPrefix))
            redisConfigs.KeyPrefix = "muonroi-demo:";
        builder.Services.AddRedis(builder.Configuration, redisConfigs);
    }
    else
    {
        builder.Services.AddSingleton<IMCacheService, InMemoryMCacheService>();
    }
    // Rule-driven AuthZ in shadow mode (session gate stays authoritative).
    builder.Services.AddMAuthorizationRuleEngine();
    // Upstream lifetime bug: AddMAuthorizationRuleEngine registers the
    // evaluator as Singleton but it consumes the scoped
    // IMRuleOrchestrator<AuthorizationRuleContext> — DI validation
    // (Development/tests) fails. Re-register the same implementation scoped.
    ServiceDescriptor? authzDescriptor = builder.Services
        .FirstOrDefault(d => d.ServiceType == typeof(IAuthorizationPolicyEvaluator));
    if (authzDescriptor?.ImplementationType is { } authzImpl)
    {
        builder.Services.Remove(authzDescriptor);
        builder.Services.AddScoped(typeof(IAuthorizationPolicyEvaluator), authzImpl);
    }
    // StudioPermissionRule is picked up by AddRulesFromAssemblies below
    // (assembly scan registers every IRule<T>); registering it explicitly
    // too would duplicate the rule code in the AuthZ orchestrator.
    builder.Services.AddScoped<AuthzShadowService>();
    builder.Services.AddSingleton<CepAbuseService>();
    builder.Services.AddScoped<RuntimeNodeExecutor>();
    builder.Services.AddScoped<RuleDepthService>();
}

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

builder.Services.AddControllers(options =>
    // Muonroi Security Testing MSEC001 declarations (public vs auth-required
    // per endpoint; undeclared endpoints fail the OSS gate in CI).
    options.Conventions.Add(
        new MuonroiRuleEngine.Api.Security.SecurityEndpointDeclarations()))
    // Only this app's controllers are mapped. Referenced Muonroi packages
    // ship their own controllers (Runtime.Web / DecisionTable.Web FEEL +
    // ruleset surfaces, AspNetCore well-known, ...); AddControllers would
    // auto-discover and expose them even when the licensed web surfaces
    // are disabled and their services unregistered (anonymous FEEL
    // evaluate + 500s, found by the MSEC001/boundary gate). The licensed
    // .Web parts return only when licensedWebEnabled.
    .ConfigureApplicationPartManager(parts =>
    {
        var ownAssembly = typeof(Program).Assembly;
        for (int i = parts.ApplicationParts.Count - 1; i >= 0; i--)
        {
            if (parts.ApplicationParts[i] is not
                Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart part)
                continue;
            if (part.Assembly == ownAssembly) continue;
            string name = part.Assembly.GetName().Name ?? "";
            bool licensedWebPart = licensedWebEnabled && name is
                "Muonroi.RuleEngine.Runtime.Web" or
                "Muonroi.RuleEngine.DecisionTable.Web";
            if (!licensedWebPart) parts.ApplicationParts.RemoveAt(i);
        }
    })
    .AddJsonOptions(options =>
{
    // All API timestamps: ISO-8601 UTC with explicit Z (see converter doc).
    options.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
    options.JsonSerializerOptions.Converters.Add(new UtcDateTimeOffsetJsonConverter());
});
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
    {
        // MSEC201 (wave15): SQLite is single-writer; without a busy
        // timeout, concurrent writes (audit + durable log batch) fail
        // instantly with "database is locked" instead of queueing.
        // Default Timeout = busy_timeout seconds. Postgres (live VPS)
        // needs no equivalent — row-level locking handles concurrency.
        string sqlite = connectionString.Contains(
                "Default Timeout", StringComparison.OrdinalIgnoreCase)
            ? connectionString
            : connectionString.TrimEnd(';') + ";Default Timeout=30";
        o.UseSqlite(sqlite);
    }
});

// Muonroi Rule Engine: orchestrator + compiled rules + source-generated rules + audit hook,
// discovered by assembly scan (Scrutor). Rules are scoped => ctor injection works.
// Core execution limits, explicit: RuleExecutionLimits.Default bounds every
// orchestrator run (60s timeout, 100k rule steps, 10k facts) unless a call
// overrides via RuleExecutionRequest. AddRuleEngine also registers the
// core IRuleIdempotencyStore (in-memory singleton) used to dedupe wizard
// publish / order-apply retries.
builder.Services.AddRuleEngine<OrderContext>(
    o => o.ExecutionLimits = RuleExecutionLimits.Default);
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
// Same core limits for decision-table execution (cell steps / input facts /
// expression length); Collect sum/min/max/count aggregation is core code.
builder.Services.AddDecisionTableEngine(
    o => o.ExecutionLimits = RuleExecutionLimits.Default);
// Unify decision-table storage: DB-backed IDecisionTableStore (cached via
// IMCacheService) replaces the package in-memory store, so Studio nodes, the
// Runtime decision-table adapter and licensed DecisionTable.Web controllers
// all see the same tables. AddDecisionTableEngine/AddDecisionTableWeb use
// AddSingleton for the store, so remove + re-register scoped (needs DbContext).
foreach (ServiceDescriptor d in builder.Services
             .Where(d => d.ServiceType == typeof(IDecisionTableStore)).ToList())
    builder.Services.Remove(d);
builder.Services.AddScoped<IDecisionTableStore, DbDecisionTableStore>();
// No decorating executor anymore: the new core DecisionTableExecutor
// implements every hit policy (incl. Collect aggregation) itself, so the
// Runtime adapter, DecisionTable.Web and Studio all use it directly.

// Muonroi PDF engine: HTML -> PDF pipeline, governance policy from PdfConfigs section.
builder.Services.AddPdf(builder.Configuration);

builder.Services.AddScoped<PricingService>();
builder.Services.AddScoped<PdfDocumentService>();
// Master-detail invoice / Excel+Word export / fillable AcroForm (core-demo-b).
builder.Services.AddScoped<OrderDocumentService>();
builder.Services.AddScoped<WorkflowSimulationService>();
builder.Services.AddScoped<PromotionWizardService>();
// Pre-publish static rule analysis (core IRuleStaticAnalyzer via
// AddDecisionTableEngine): overlap/conflict/gap warnings in Vietnamese.
builder.Services.AddScoped<RuleStaticAnalysisService>();
builder.Services.AddScoped<GoldenOrderService>();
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
builder.Services.AddSingleton<WebhookReplayCache>();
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
// Per-token session revocation (jti) via the building-block store.
// In-memory = single instance (demo VPS); multi-instance deployments
// must swap in Muonroi.Auth RedisTokenRevocationStore.
builder.Services.AddSingleton<Muonroi.Auth.Jwt.ITokenRevocationStore,
    Muonroi.Auth.Jwt.TokenRevocationStore>();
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
// P1: Excel/CSV import-export + Zalo/Telegram channels on the same vault.
builder.Services.AddScoped<DataExchangeService>();
// P5: published automation workflows with a data trigger source run when
// a record is created in Data (manual create or Excel/CSV import).
builder.Services.AddScoped<DataTriggerService>();
builder.Services.AddHttpClient(NotifyChannelService.HttpClientName,
    c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<NotifyChannelService>();
builder.Services.AddSingleton<IGmailSmtpSender, GmailSmtpSender>();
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
builder.Services.AddScoped<AuditService>();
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
    ISystemExecutionContextAccessor executionContext =
        app.Services.GetRequiredService<ISystemExecutionContextAccessor>();
    app.Use(async (context, next) =>
    {
        UserAuthService.SessionUser? session = tenantAuth.Resolve(context);
        Muonroi.Tenancy.Core.TenantContext.CurrentTenantId =
            session is { IsHostAdmin: false } ? session.TenantId : null;
        // Building-block execution context (tenant/user/permissions claims):
        // the Runtime file store partitions rulesets by this tenant and
        // RulesEngineService resolves canary routing from it.
        if (session is not null)
        {
            executionContext.Set(new SystemExecutionContext(
                tenantId: session.IsHostAdmin ? "default" : session.TenantId,
                userId: session.Id.ToString(),
                username: session.Email,
                correlationId: context.TraceIdentifier,
                accessToken: null, apiKey: null, isAuthenticated: true,
                permissions: session.PermissionsList,
                sourceType: "studio-session"));
        }
        try { await next(); }
        finally
        {
            Muonroi.Tenancy.Core.TenantContext.CurrentTenantId = null;
            executionContext.Clear();
        }
    });
}
app.UseCors();
// Swagger is a public API map: Development only by default (MSEC004
// posture gate). Set Swagger:Enabled=true to expose it elsewhere on purpose.
// The UI links to the always-available /api-docs.html instead of /swagger,
// so production never shows a dead Swagger link; /api/info below only
// advertises /swagger when it is actually served.
bool swaggerEnabled = app.Environment.IsDevelopment() ||
    builder.Configuration.GetValue("Swagger:Enabled", false);
if (swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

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
app.MapHub<StudioHub>("/hubs/studio")
    .WithMetadata(new Muonroi.AspNetCore.Attributes.AuthorizePermissionAttribute(
        MuonroiRuleEngine.Api.Services.Permissions.DashboardView))
    // Real gate, not just metadata (MSEC112): anonymous negotiate/connect
    // is rejected with 401 before SignalR issues a connection token. The
    // session check mirrors StudioHub.ResolveUser (cookie/Bearer session,
    // or ?access_token= for browser WebSocket clients).
    .AddEndpointFilter(async (context, next) =>
    {
        HttpContext http = context.HttpContext;
        var auth = http.RequestServices.GetRequiredService<UserAuthService>();
        if (auth.Resolve(http) is not null ||
            auth.TryValidate(http.Request.Query["access_token"]) is not null)
            return await next(context);
        return Results.Json(new
        {
            error = "Bạn cần đăng nhập để dùng tính năng realtime của Studio."
        }, statusCode: StatusCodes.Status401Unauthorized);
    });
app.MapGet("/health", () => Results.Ok(new { status = "Healthy", service = "muonroi-rule-engine" }))
    .WithMetadata(new Muonroi.Core.Abstractions.SecurityTesting.MPublicEndpointAttribute(
        "Liveness probe for the reverse proxy / container healthcheck; no data."));
app.MapGet("/api/info", () => Results.Ok(new
{
    service = "Muonroi E-commerce Pricing Rule Engine",
    apiDocs = "/api-docs.html",
    swagger = swaggerEnabled ? "/swagger" : null,
    health = "/health",
    catalog = "/api/rules/catalog",
    studio = "/studio.html",
    agentManifest = "/api/agent/manifest",
    licenseStatus = "/api/license/status",
    uiContract = "/api/ui/contract",
    uiActivationStatus = "/api/ui/activation-status",
    auth = "/api/auth/login",
    ruleDepth = "/api/rule-depth/capabilities"
})).WithMetadata(new Muonroi.Core.Abstractions.SecurityTesting.MPublicEndpointAttribute(
    "Public service index for the landing page; links only, no tenant data."));

// Angular host (deployed separately, not in this repo) lives under /app;
// SPA deep links fall back to its index.html when present.
app.MapFallback("/app/{*path}", async context =>
{
    // Endpoint routing matches this fallback for asset URLs too, which makes
    // UseStaticFiles skip them; serve existing files explicitly, SPA-fallback
    // only for extensionless deep links. (Ported from origin c7d709e.)
    var appRoot = Path.GetFullPath(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "app"));
    var rel = context.Request.RouteValues["path"]?.ToString() ?? string.Empty;
    var candidate = Path.GetFullPath(Path.Combine(appRoot, rel));
    if (rel.Length > 0 && candidate.StartsWith(appRoot + Path.DirectorySeparatorChar) && File.Exists(candidate))
    {
        var provider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        context.Response.ContentType = provider.TryGetContentType(candidate, out var ct) ? ct : "application/octet-stream";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(candidate);
        return;
    }
    if (Path.HasExtension(rel))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var index = Path.Combine(appRoot, "index.html");
    if (File.Exists(index))
    {
        context.Response.ContentType = "text/html";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(index);
    }
    else
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
    }
}).WithMetadata(new Muonroi.Core.Abstractions.SecurityTesting.MPublicEndpointAttribute(
    "Angular SPA shell + static assets; no tenant data, API calls authenticate separately."));

await app.RunAsync();

/// <summary>Exposed for WebApplicationFactory integration tests.</summary>
public partial class Program;
