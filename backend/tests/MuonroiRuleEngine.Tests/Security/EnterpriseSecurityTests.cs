#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Options;
using Xunit;
using Xunit.Abstractions;

namespace MuonroiRuleEngine.Tests.Security;

/// <summary>
/// Enterprise runtime audit (Muonroi.SecurityTesting.Enterprise 3.0.0,
/// MSEC101-MSEC107) through the real orchestrator + PersonaAdapter.
/// The plugin enforces the security.runtime_audit license gate against
/// the app's real LicenseState/ILicenseGuard — nothing is faked:
///  - unlicensed (local/CI without license env): the plugin must throw
///    SecurityTestingLicenseException, and the equivalent attack
///    scenarios run as manual tests in ManualSecurityScenarioTests;
///  - licensed (deployed demo: Enterprise wildcard license via env):
///    the full 7-persona audit executes and must produce no findings
///    outside the documented model-mismatch classes below.
/// </summary>
public sealed class EnterpriseSecurityTests(
    SecurityFactory factory, ITestOutputHelper output)
    : IClassFixture<SecurityFactory>
{
    // Documented model mismatches between the Enterprise runner's
    // assumptions and this demo's auth design (verified by manual tests):
    //  1. TenantHeaderClaimMismatch: the demo ignores X-Tenant-Id entirely
    //     (session tenant is authoritative), so a valid owner session with
    //     a foreign header still succeeds — scoped to its OWN tenant.
    //     Manual test proves no foreign data is returned.
    //  2. Session-only endpoints (me / activation-token / impersonate-stop
    //     / authz-evaluate) require a fresh session but no feature
    //     permission; their MSEC001 declaration names dashboard.view, so
    //     the BFLA persona (zero permissions) is still accepted by design.
    private static bool IsDocumentedModelMismatch(MSecurityFinding f) =>
        (f.RuleId == MSecurityRuleIds.MSEC101 &&
         f.Message.Contains("TenantHeaderClaimMismatch")) ||
        (f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId is
            "GET /api/auth/me" or "POST /api/ui/activation-token" or
            "POST /api/admin/impersonate/stop" or
            "POST /api/rule-depth/authz/evaluate");

    [Fact]
    public async Task EnterpriseAudit_RunsOnlyWhenLicenseGrantsRuntimeAudit()
    {
        ILicenseGuard? guard = factory.Services.GetService<ILicenseGuard>();
        bool licensed = new SecurityEnterpriseLicenseGate(guard).IsLicensed();
        output.WriteLine($"Enterprise licensed (real state): {licensed}");

        SecurityHostContext host = new(factory);
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableBoundaryValidationRunner = false,
            EnableEnterprisePluginIfRegistered = true
        };
        var orchestrator = new SecurityAuditOrchestrator();

        if (!licensed)
        {
            // Gate must fail loudly, never silently skip the audit.
            await Assert.ThrowsAsync<SecurityTestingLicenseException>(
                () => orchestrator.RunAuditAsync(host, options));
            return;
        }

        MSecurityAuditReport report = await orchestrator.RunAuditAsync(host, options);
        output.WriteLine(
            $"PersonaProbes={report.Coverage.PersonaProbesExecuted} " +
            $"IastProbes={report.Coverage.IastProbesExecuted} " +
            $"Findings={report.Findings.Count}");
        foreach (MSecurityFinding f in report.Findings)
            output.WriteLine($"[{f.RuleId}] {f.EndpointId}: {f.Message} | Evidence: {f.Evidence}");

        Assert.True(report.Coverage.PersonaProbesExecuted > 0);
        List<MSecurityFinding> unexpected = report.Findings
            .Where(f => !IsDocumentedModelMismatch(f)).ToList();
        Assert.True(unexpected.Count == 0,
            "Enterprise findings:\n" + string.Join("\n", unexpected.Select(f =>
                $"[{f.RuleId}] {f.EndpointId}: {f.Message}")));
    }
}
