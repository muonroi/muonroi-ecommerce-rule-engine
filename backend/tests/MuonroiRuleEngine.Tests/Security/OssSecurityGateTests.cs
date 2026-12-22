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
/// Muonroi Security Testing OSS gate (Muonroi.SecurityTesting 3.0.0,
/// Apache-2.0) against the demo in Production posture:
///  MSEC001 every endpoint declared public-with-reason or auth-required
///  MSEC002 no direct MEntity binding / sensitive entity exposure
///  MSEC003 DTO/EF validation drift + pagination bounds (static), and the
///          1-at-a-time boundary mutation runner must not produce 5xx
///  MSEC004 host posture (public Swagger / deep-trace / tenant claim)
/// The Enterprise plugin is disabled in this run; its license gate is
/// verified separately in EnterpriseSecurityTests.
/// </summary>
public sealed class OssSecurityGateTests(
    SecurityFactory factory, ITestOutputHelper output)
    : IClassFixture<SecurityFactory>
{
    [Fact]
    public async Task OssGate_Msec001To004_AndBoundaryRunner_ZeroBlockingFindings()
    {
        SecurityHostContext host = new(factory);
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableBoundaryValidationRunner = true,
            MaxBoundaryMutationsPerEndpoint = 30,
            EnableEnterprisePluginIfRegistered = false,
            // Waves 2-3 OSS packs, explicit so a future default flip
            // cannot silently shrink the gate: MSEC203/MSEC205
            // business-logic + MSEC111-MSEC113 IAST sink probes.
            EnableBuiltInBusinessLogicPacks = true,
            EnableBuiltInSinkProbes = true,
            EnableBehavioralAuthVerification = true,
            DefaultHeaders = new Dictionary<string, string>
            {
                ["X-Api-Key"] = SecurityFactory.ApiKey
            },
            // Static MSEC003 suppressions only (pagination clamped in code);
            // MSEC001/MSEC101-107 can never be baselined (enforced upstream).
            BaselineFilePath = Path.Combine(
                AppContext.BaseDirectory, "Security", "security-baseline.json"),
            SarifOutputPath = Environment.GetEnvironmentVariable("SECURITY_SARIF_PATH")
                ?? Path.Combine(
                    Path.GetTempPath(), $"muonroi-security-{Guid.NewGuid():N}.sarif")
        };

        MSecurityAuditReport report = await new SecurityAuditOrchestrator()
            .RunAuditAsync(host, options);

        output.WriteLine(
            $"Endpoints={report.Coverage.TotalEndpoints} " +
            $"BoundaryMutations={report.Coverage.BoundaryMutationsExecuted} " +
            $"BusinessLogicProbes={report.Coverage.BusinessLogicProbesExecuted} " +
            $"IastProbes={report.Coverage.IastProbesExecuted} " +
            $"Unhandled5xx={report.Coverage.UnhandledServerErrors} " +
            $"Findings={report.Findings.Count}");
        foreach (MSecurityFinding f in report.Findings)
            output.WriteLine($"[{f.RuleId}] {f.EndpointId} {f.LocationMember}: {f.Message}");

        Assert.True(report.Coverage.TotalEndpoints >= 100,
            $"Scanner saw only {report.Coverage.TotalEndpoints} endpoints; " +
            "the gate would be vacuous.");
        Assert.True(report.Coverage.BoundaryMutationsExecuted > 0,
            "Boundary runner executed no mutations.");
        Assert.Equal(0, report.Coverage.UnhandledServerErrors);

        // Blocking semantics match upstream HasBlockingFailures
        // (Waves 1-12): Info advisories and behaviorally verified
        // static findings (anonymous probe got 401/403) are reported
        // above but do not fail the gate.
        List<MSecurityFinding> blocking = report.Findings
            .Where(f => !f.IsSuppressedByBaseline
                        && !f.IsBehavioralVerified
                        && f.Severity >= MSecuritySeverity.Low)
            .ToList();
        Assert.True(blocking.Count == 0,
            "OSS security gate findings:\n" + string.Join("\n", blocking.Select(f =>
                $"[{f.RuleId}] ({f.Severity}) {f.EndpointId} {f.LocationMember}: {f.Message}")));
        Assert.False(report.HasBlockingFailures);
        Assert.True(File.Exists(options.SarifOutputPath), "SARIF report not written.");
    }

    /// <summary>
    /// The Enterprise license gate (security.runtime_audit) evaluated
    /// against the app's REAL license state: no license material is
    /// injected in tests, so locally this must deny; on the deployed demo
    /// (Enterprise wildcard license via env) the same code path grants.
    /// This test never fakes a LicenseState — it asserts the gate agrees
    /// with whatever the app actually resolved at startup.
    /// </summary>
    [Fact]
    public void EnterpriseLicenseGate_AgreesWithRealLicenseState()
    {
        LicenseState state = factory.Services.GetRequiredService<LicenseState>();
        ILicenseGuard? guard = factory.Services.GetService<ILicenseGuard>();
        var gate = new SecurityEnterpriseLicenseGate(guard);

        bool expected = guard is not null &&
            (guard.HasFeature("security.runtime_audit") ||
             (guard.Tier == LicenseTier.Enterprise &&
              (guard.Current is null || guard.Current.IsValid)));
        output.WriteLine(
            $"LicenseState: valid={state.IsValid} tier={state.TrustedTier}; " +
            $"ILicenseGuard registered={guard is not null} " +
            $"type={guard?.GetType().FullName} guardTier={guard?.Tier} " +
            $"hasRuntimeAudit={guard?.HasFeature("security.runtime_audit")} " +
            $"currentValid={guard?.Current?.IsValid} currentTier={guard?.Current?.TrustedTier}; " +
            $"gate licensed={gate.IsLicensed()}");
        Assert.Equal(expected, gate.IsLicensed());
        if (!expected)
            Assert.Throws<SecurityTestingLicenseException>(() => gate.EnsureLicensed());
    }
}
