using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Options;

namespace MuonroiRuleEngine.Tests.Security;

/// <summary>
/// In-process host for the Muonroi Security Testing suite, configured like
/// the deployed demo: Production environment (so the MSEC004 posture gate
/// sees the real swagger/trace posture), ApiKey + AgentApiKey set (so the
/// mutation gate and Agent API guard are actually on), fixed auth signing
/// key (persona adapter re-issues real demo sessions), isolated SQLite DB.
/// License material is NOT injected: the app's real LicenseState decides
/// whether the Enterprise plugin may run (see EnterpriseSecurityTests).
/// </summary>
public sealed class SecurityFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "security-test-api-key-0123456789abcdef";
    public const string AuthSigningKey = "security-test-auth-signing-key-0123456789abcdef";

    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"muonroi-security-{Guid.NewGuid():N}.db");
    private readonly string _rulesetRoot =
        Path.Combine(Path.GetTempPath(), $"muonroi-security-rulesets-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={_dbPath}");
        builder.UseSetting("Schedule:Enabled", "false");
        builder.UseSetting("RuleStore:RootPath", _rulesetRoot);
        builder.UseSetting("ApiKey", ApiKey);
        builder.UseSetting("AgentApiKey", ApiKey);
        builder.UseSetting("Auth:SigningKey", AuthSigningKey);
        builder.UseSetting("Auth:RequireUserForMutations", "true");
        builder.ConfigureServices(services =>
        {
            services.AddMuonroiSecurityTesting(options =>
            {
                options.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                options.EnableBoundaryValidationRunner = true;
                options.MaxBoundaryMutationsPerEndpoint = 30;
                // Boundary mutations run as the trusted ApiKey caller so they
                // reach DTO validation instead of stopping at the auth gate.
                options.DefaultHeaders = new Dictionary<string, string>
                {
                    ["X-Api-Key"] = ApiKey
                };
            });
            // Enterprise plugin registration is inert until the orchestrator
            // invokes it; the plugin itself enforces the
            // security.runtime_audit license gate before any probe runs.
            services.AddMuonroiSecurityTestingEnterprise(options =>
            {
                options.TenantAId = PersonaAdapter.TenantA;
                options.TenantBId = PersonaAdapter.TenantB;
                options.UserAId = PersonaAdapter.UserA;
                options.UserBId = PersonaAdapter.UserB;
                options.ExportComplianceEvidencePack = false;
            });
            services.AddScoped<ISecurityDataSeeder, PersonaAdapter>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
        try { Directory.Delete(_rulesetRoot, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// ISecurityTestHostContext over the WebApplicationFactory. CreateClient
/// wraps the test-server handler with the persona adapter, which translates
/// Enterprise persona JWTs (Muonroi building-block claim shape) into real
/// demo session tokens / Agent API key headers — see PersonaAdapter.
/// </summary>
public sealed class SecurityHostContext(SecurityFactory factory) : ISecurityTestHostContext
{
    public IServiceProvider Services => factory.Services;
    public IDictionary<string, object?> Properties { get; } =
        new Dictionary<string, object?>();

    public HttpClient CreateClient() =>
        factory.CreateDefaultClient(new PersonaAdapterHandler(factory.Services));
}
