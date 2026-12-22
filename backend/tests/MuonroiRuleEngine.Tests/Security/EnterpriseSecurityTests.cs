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
/// Enterprise runtime audit (Muonroi.SecurityTesting.Enterprise
/// 3.1.0-dev from muonroi-building-block develop 1d19d1b2, Waves 1-12:
/// MSEC101-MSEC113 persona/IAST + MSEC201-MSEC205 business-logic packs)
/// through the real orchestrator + PersonaAdapter. The heavyweight
/// deep-simulation run (MSEC301-MSEC313) lives in
/// FullEnterpriseAuditTests (MUONROI_SECURITY_FULL=1, licensed only).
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
    //  3. MSEC303 post-revoke replay on PUBLIC-declared endpoints
    //     (capabilities / cep-status / rulesets list+versions): these
    //     are declared public in SecurityEndpointDeclarations
    //     (public-seed read, anonymous gets the same 200 and the same
    //     public-tenant data; TenantScope pins a revoked/invalid
    //     session back to the public tenant, never the caller's).
    //     The C5 chain does not consult the public declaration, so a
    //     200 there proves nothing about revocation. Auth-required
    //     endpoints are NOT exempt: per-token jti revocation is real
    //     (ITokenRevocationStore + PersonaAdapter translation) and
    //     GET /api/api-keys must 401 for the revoked persona.
    //  4. MSEC204 billing cancel/cancel-renewal duplicate terminal
    //     transition: idempotent by design (standard billing API — a
    //     retried/double-clicked cancel returns 200 +
    //     alreadyCancelled=true, same end state, no duplicate audit or
    //     state change; Wave15EnterpriseFixTests proves both). The
    //     state-machine pack cannot see the marker, so this is a
    //     documented mismatch, not a bypass. Any other MSEC204 endpoint
    //     still fails.
    internal static bool IsDocumentedModelMismatch(MSecurityFinding f) =>
        (f.RuleId == MSecurityRuleIds.MSEC101 &&
         f.Message.Contains("TenantHeaderClaimMismatch")) ||
        (f.RuleId == MSecurityRuleIds.MSEC102 && f.EndpointId is
            "GET /api/auth/me" or "POST /api/ui/activation-token" or
            "POST /api/admin/impersonate/stop" or
            "POST /api/rule-depth/authz/evaluate") ||
        (f.RuleId == MSecurityRuleIds.MSEC303 &&
         f.Message.Contains("Post-revoke token replay") &&
         f.EndpointId is
            "GET /api/rule-depth/capabilities" or
            "GET /api/rule-depth/cep/status" or
            "GET /api/rule-depth/rulesets" or
            "GET /api/rule-depth/rulesets/{workflowName}/versions") ||
        (f.RuleId == MSecurityRuleIds.MSEC204 &&
         f.EndpointId is
            "POST /api/billing/cancel" or
            "POST /api/billing/cancel-renewal");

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
            $"Endpoints={report.Coverage.TotalEndpoints} " +
            $"PersonaProbes={report.Coverage.PersonaProbesExecuted} " +
            $"IastProbes={report.Coverage.IastProbesExecuted} " +
            $"BusinessLogicProbes={report.Coverage.BusinessLogicProbesExecuted} " +
            $"Findings={report.Findings.Count}");
        foreach (MSecurityFinding f in report.Findings)
            output.WriteLine(
                $"[{f.RuleId}] ({f.Severity}) {f.EndpointId}: {f.Message} | Evidence: {f.Evidence}");

        Assert.True(report.Coverage.PersonaProbesExecuted > 0);
        // Blocking semantics match upstream HasBlockingFailures:
        // Info advisories, baseline-suppressed and behaviorally
        // verified findings are reported above but do not fail.
        List<MSecurityFinding> unexpected = report.Findings
            .Where(f => !f.IsSuppressedByBaseline
                        && !f.IsBehavioralVerified
                        && f.Severity >= MSecuritySeverity.Low
                        && !IsDocumentedModelMismatch(f)).ToList();
        Assert.True(unexpected.Count == 0,
            "Enterprise findings:\n" + string.Join("\n", unexpected.Select(f =>
                $"[{f.RuleId}] {f.EndpointId}: {f.Message}")));
    }
}
