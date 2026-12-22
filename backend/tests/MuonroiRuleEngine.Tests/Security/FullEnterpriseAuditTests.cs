#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Text;
using System.Text.Json;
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
/// Full latest-suite audit (Muonroi.SecurityTesting[.Enterprise]
/// 3.1.0-dev packed from muonroi-building-block develop
/// 1d19d1b205dd7f8a770cee5361ad58f64967b394, Waves 1-12):
/// static MSEC001-004 + boundary runner + Enterprise persona/IAST
/// MSEC101-113 + business-logic packs MSEC201-205 + deep runtime
/// simulation MSEC301-313 (combinatorial flows, IL branch seeds,
/// coverage-guided fuzz, gRPC/event/background-job simulation).
///
/// This is the heavyweight run: it only executes when
/// MUONROI_SECURITY_FULL=1 is set (isolated in-process test host,
/// never production). Without the flag the test reports itself as
/// not run instead of silently passing a vacuous audit; the
/// always-on CI gate remains OssSecurityGateTests +
/// EnterpriseSecurityTests + ManualSecurityScenarioTests.
///
/// License modes (deep simulation MSEC301-313, business-logic packs
/// and sink probes are OSS orchestrator phases, verified against
/// SecurityAuditOrchestrator at 1d19d1b2; only the persona/IAST
/// plugin phase is Enterprise-gated):
///  - licensed (security.runtime_audit via env): Enterprise plugin
///    ON, persona probes must execute;
///  - unlicensed: Enterprise plugin explicitly OFF, everything else
///    still runs at full depth, and the summary records
///    EnterprisePlugin=disabled-unlicensed so the pending licensed
///    persona run can never be mistaken for a completed one.
/// Findings are dumped to $SECURITY_REPORT_DIR (default /tmp) as JSON
/// plus SARIF/HTML/graph artifacts for classification.
/// </summary>
public sealed class FullEnterpriseAuditTests(
    SecurityFactory factory, ITestOutputHelper output)
    : IClassFixture<SecurityFactory>
{
    [Fact]
    public async Task FullAudit_LatestSuite_ZeroUnexpectedFindings()
    {
        if (Environment.GetEnvironmentVariable("MUONROI_SECURITY_FULL") != "1")
        {
            output.WriteLine(
                "MUONROI_SECURITY_FULL != 1: full Wave 1-12 audit NOT run " +
                "(set it in a licensed, isolated test environment).");
            return;
        }

        ILicenseGuard? guard = factory.Services.GetService<ILicenseGuard>();
        bool licensed = new SecurityEnterpriseLicenseGate(guard).IsLicensed();
        output.WriteLine($"Enterprise licensed (real state): {licensed}");
        if (!licensed)
            output.WriteLine(
                "UNLICENSED MODE: Enterprise persona/IAST plugin phase " +
                "(MSEC101-110) NOT run - pending a real Enterprise " +
                "license (security.runtime_audit) via env. Deep " +
                "simulation, boundary, business-logic and sink probes " +
                "still run at full depth.");

        string reportDir = Environment.GetEnvironmentVariable("SECURITY_REPORT_DIR")
            ?? Path.Combine(Path.GetTempPath(), "muonroi-security-full");
        Directory.CreateDirectory(reportDir);

        SecurityHostContext host = new(factory);
        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
            EnableBoundaryValidationRunner = true,
            MaxBoundaryMutationsPerEndpoint = 30,
            EnableEnterprisePluginIfRegistered = licensed,
            EnableBuiltInBusinessLogicPacks = true,
            EnableBuiltInSinkProbes = true,
            EnableBehavioralAuthVerification = true,
            EnableDeepRuntimeSimulation = true,
            EnableIlBranchSeedFuzzing = true,
            EnableCoverageGuidedFuzzing = true,
            EnableAdaptiveRandomWalk = true,
            EnableGrpcServerSimulation = true,
            EnableEventConsumerSimulation = true,
            EnableBackgroundJobSimulation = true,
            SimulationTimeBudget = TimeSpan.FromMinutes(12),
            MaxSimulationRequests = 2000,
            DefaultHeaders = new Dictionary<string, string>
            {
                ["X-Api-Key"] = SecurityFactory.ApiKey
            },
            BaselineFilePath = Path.Combine(
                AppContext.BaseDirectory, "Security", "security-baseline.json"),
            SarifOutputPath = Path.Combine(reportDir, "security-full.sarif"),
            HtmlReportOutputPath = Path.Combine(reportDir, "security-full.html"),
            GraphOutputPath = Path.Combine(reportDir, "security-graph.json"),
            ReproducerOutputDirectory = Path.Combine(reportDir, "reproducers")
        };

        MSecurityAuditReport report = await new SecurityAuditOrchestrator()
            .RunAuditAsync(host, options);

        var summary = new StringBuilder();
        summary.AppendLine(
            $"Licensed={licensed} " +
            $"EnterprisePlugin={(licensed ? "enabled" : "disabled-unlicensed")}");
        summary.AppendLine(
            $"Endpoints={report.Coverage.TotalEndpoints} " +
            $"StaticAudited={report.Coverage.StaticAuditedEndpoints} " +
            $"BoundaryMutations={report.Coverage.BoundaryMutationsExecuted} " +
            $"Unhandled5xx={report.Coverage.UnhandledServerErrors} " +
            $"PersonaProbes={report.Coverage.PersonaProbesExecuted} " +
            $"IastProbes={report.Coverage.IastProbesExecuted} " +
            $"BusinessLogicProbes={report.Coverage.BusinessLogicProbesExecuted} " +
            $"SimulationFlowChains={report.Coverage.SimulationFlowChainsExecuted} " +
            $"GrpcDiscovered={report.Coverage.GrpcMethodsDiscovered} " +
            $"GrpcProbed={report.Coverage.GrpcMethodsProbed} " +
            $"EventConsumersDiscovered={report.Coverage.EventConsumersDiscovered} " +
            $"EventConsumersReached={report.Coverage.EventConsumersReachedHandler} " +
            $"BackgroundJobsDiscovered={report.Coverage.BackgroundJobsDiscovered} " +
            $"BackgroundJobsExecuted={report.Coverage.BackgroundJobsExecuted} " +
            $"SignalRHubs={report.Coverage.SignalRHubsDiscovered} " +
            $"SignalRMethodsProbed={report.Coverage.SignalRHubMethodsProbed} " +
            $"Findings={report.Findings.Count} " +
            $"Blocking={report.HasBlockingFailures}");
        summary.AppendLine(
            "UnsupportedPersonas=" +
            string.Join(",", report.Coverage.UnsupportedPersonas));
        summary.AppendLine(
            "SkippedRoleGatedEndpoints=" +
            string.Join(" | ", report.Coverage.SkippedRoleGatedEndpoints));
        foreach (IGrouping<string, MSecurityFinding> group in report.Findings
                     .GroupBy(f => f.RuleId).OrderBy(g => g.Key))
            summary.AppendLine($"Rule {group.Key}: {group.Count()} finding(s)");
        foreach (MSecurityFinding f in report.Findings)
            summary.AppendLine(
                $"[{f.RuleId}] ({f.Severity}) runtime={f.IsRuntimeFinding} " +
                $"suppressed={f.IsSuppressedByBaseline} " +
                $"behavioralVerified={f.IsBehavioralVerified} " +
                $"{f.EndpointId} {f.LocationType}.{f.LocationMember}: " +
                $"{f.Message} | Evidence: {f.Evidence} | {f.CweId} {f.OwaspApiCategory}");
        output.WriteLine(summary.ToString());
        await File.WriteAllTextAsync(
            Path.Combine(reportDir, "security-full-summary.txt"), summary.ToString());
        await File.WriteAllTextAsync(
            Path.Combine(reportDir, "security-full-findings.json"),
            JsonSerializer.Serialize(report.Findings,
                new JsonSerializerOptions { WriteIndented = true }));

        Assert.True(report.Coverage.TotalEndpoints >= 100,
            $"Scanner saw only {report.Coverage.TotalEndpoints} endpoints.");
        if (licensed)
            Assert.True(report.Coverage.PersonaProbesExecuted > 0,
                "Licensed run executed no Enterprise persona probes.");
        else
            Assert.Equal(0, report.Coverage.PersonaProbesExecuted);
        Assert.True(report.Coverage.IastProbesExecuted > 0);
        Assert.True(report.Coverage.BoundaryMutationsExecuted > 0);
        Assert.True(report.Coverage.SimulationFlowChainsExecuted > 0,
            "Deep runtime simulation executed no flow chains.");

        List<MSecurityFinding> unexpected = report.Findings
            .Where(f => !f.IsSuppressedByBaseline
                        && !f.IsBehavioralVerified
                        && f.Severity >= MSecuritySeverity.Low
                        && !EnterpriseSecurityTests.IsDocumentedModelMismatch(f))
            .ToList();
        Assert.True(unexpected.Count == 0,
            "Full-audit unexpected findings:\n" + string.Join("\n",
                unexpected.Select(f =>
                    $"[{f.RuleId}] ({f.Severity}) {f.EndpointId}: {f.Message}")));
    }
}
