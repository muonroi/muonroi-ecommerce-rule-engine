#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Logging;
using MuonroiRuleEngine.Api.Services;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// P7 nhánh B — AUDIT BỀN VỮNG (blind vòng 9: Nhật ký một phần in-memory
/// 500 mục mất khi restart). Chứng minh:
///  1. Ghi ở host 1, tắt host (restart), host 2 cùng DB đọc lại được cả
///     audit lẫn log hệ thống của shop.
///  2. Lọc theo loại/hành động/thời gian/từ khoá + phân trang đúng tổng.
///  3. Xuất CSV/JSON cùng bộ lọc, không lộ secret (scrub cả lúc ghi lẫn
///     lúc đọc/xuất).
///  4. Cách ly tenant; đăng nhập thành công/thất bại vào audit bền vững,
///     email lạ chỉ host thấy.
///  5. Retention prune xoá dòng quá hạn, giữ dòng mới; chính sách ghi
///     (ShouldPersist) loại EF/Debug khỏi bảng.
/// </summary>
public sealed class P7DurableAuditTests
{
    public sealed class Factory(string dbPath) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:AppDb", $"Data Source={dbPath}");
            builder.UseSetting("Schedule:Enabled", "false");
            // Fixed signing key so the session token survives the simulated
            // restart exactly like production with Auth__SigningKey set.
            builder.UseSetting("Auth:SigningKey",
                "p7-durable-audit-test-signing-key-0123456789");
            builder.UseEnvironment("Development");
        }
    }

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"muonroi-p7b-{Guid.NewGuid():N}.db");

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Raw)>
        SendAsync(HttpClient client, HttpMethod method, string url,
            object? body = null, string? token = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage res = await client.SendAsync(req);
        string raw = await res.Content.ReadAsStringAsync();
        JsonElement parsed = string.IsNullOrWhiteSpace(raw) || raw[0] != '{'
            ? default : JsonDocument.Parse(raw).RootElement.Clone();
        return (res.StatusCode, parsed, raw);
    }

    private static async Task<(string Token, string TenantId)> GuestAsync(
        HttpClient client)
    {
        var (status, body, _) = await SendAsync(client, HttpMethod.Post,
            "/api/auth/guest", new { });
        Assert.Equal(HttpStatusCode.Created, status);
        return (body.GetProperty("token").GetString()!,
            body.GetProperty("user").GetProperty("tenantId").GetString()!);
    }

    [Fact]
    public async Task AuditAndSystemLog_SurviveRestart_SameDatabaseNewHost()
    {
        string dbPath = NewDbPath();
        string token, tenantId;
        using (var factory1 = new Factory(dbPath))
        {
            HttpClient client = factory1.CreateClient();
            (token, tenantId) = await GuestAsync(client);
            var (status, logs, _) = await SendAsync(client, HttpMethod.Get,
                $"/api/studio/logs?take=100&q={tenantId}", token: token);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(logs.GetProperty("durable").GetBoolean());
            Assert.Equal(90, logs.GetProperty("retentionDays").GetInt32());
            Assert.Equal(365, logs.GetProperty("auditRetentionDays").GetInt32());
            Assert.Contains("không mất", logs.GetProperty("note").GetString());
            var sources = logs.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("source").GetString()).ToHashSet();
            Assert.Contains("audit", sources);
            Assert.Contains("system", sources);
        } // host tắt = restart container

        using var factory2 = new Factory(dbPath);
        HttpClient client2 = factory2.CreateClient();
        var (status2, logs2, raw2) = await SendAsync(client2, HttpMethod.Get,
            $"/api/studio/logs?take=100&q={tenantId}", token: token);
        Assert.Equal(HttpStatusCode.OK, status2);
        var entries = logs2.GetProperty("entries").EnumerateArray().ToList();
        Assert.Contains(entries, e =>
            e.GetProperty("source").GetString() == "audit" &&
            e.GetProperty("action").GetString() == "demo.session.create");
        Assert.Contains(entries, e =>
            e.GetProperty("source").GetString() == "system" &&
            e.GetProperty("message").GetString()!.Contains(tenantId));
        Assert.All(entries, e =>
            Assert.Equal(tenantId, e.GetProperty("tenantId").GetString()));
        Assert.DoesNotContain("500 dòng", raw2);
    }

    [Fact]
    public async Task Filters_Pagination_ExportCsvJson_NoSecretLeak()
    {
        string dbPath = NewDbPath();
        using var factory = new Factory(dbPath);
        HttpClient client = factory.CreateClient();
        (string token, string tenantId) = await GuestAsync(client);

        using (IServiceScope scope = factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            AuditService audit = scope.ServiceProvider.GetRequiredService<AuditService>();
            for (int i = 0; i < 12; i++)
            {
                db.AuditLogs.Add(new AuditLog
                {
                    ActorEmail = "p7b@test.local", Action = "workflow.publish",
                    TargetType = "Tenant", TargetId = tenantId,
                    TenantId = tenantId, Details = $"P7B page item {i}",
                    CreatedAt = DateTime.UtcNow.AddMinutes(-i)
                });
            }
            // Raw row bypassing RecordAsync: read/export scrub must catch it.
            db.AuditLogs.Add(new AuditLog
            {
                ActorEmail = "p7b@test.local", Action = "credential.save",
                TargetType = "Tenant", TargetId = tenantId, TenantId = tenantId,
                Details = "P7B secret muonroi_0123456789abcdef0123456789abcdef " +
                          "Bearer abcdefghijklmnopqrstuvwxyz password=hunter2secret " +
                          "https://hooks.slack.com/services/T000/B000/xxxx",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            await audit.RecordAsync(tenantId, "p7b@test.local", "apikey.create",
                "P7B written secret token=should-not-appear");
        }

        // Pagination: 12 rows, pageSize 5 => 5/5/2, disjoint, exact total.
        var seen = new HashSet<string>();
        foreach ((int page, int expect) in new[] { (1, 5), (2, 5), (3, 2) })
        {
            var (status, logs, _) = await SendAsync(client, HttpMethod.Get,
                $"/api/studio/logs?type=audit&action=workflow.publish" +
                $"&q=P7B%20page&page={page}&pageSize=5", token: token);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(12, logs.GetProperty("total").GetInt32());
            Assert.Equal(3, logs.GetProperty("totalPages").GetInt32());
            var messages = logs.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("message").GetString()!).ToList();
            Assert.Equal(expect, messages.Count);
            Assert.All(messages, m => Assert.True(seen.Add(m), $"trùng trang: {m}"));
        }

        // Time filter excludes everything when window is in the past.
        string from = Uri.EscapeDataString(
            DateTime.UtcNow.AddDays(-2).ToString("o"));
        string to = Uri.EscapeDataString(
            DateTime.UtcNow.AddDays(-1).ToString("o"));
        var (_, past, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?type=audit&q=P7B&from={from}&to={to}", token: token);
        Assert.Equal(0, past.GetProperty("total").GetInt32());

        // Type filter: system only => no audit rows.
        var (_, sysOnly, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?type=system&q={tenantId}", token: token);
        Assert.All(sysOnly.GetProperty("entries").EnumerateArray(), e =>
            Assert.Equal("system", e.GetProperty("source").GetString()));

        // Secret scrub on read + export.
        var (_, secretLogs, secretRaw) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs?type=audit&q=P7B%20secret", token: token);
        Assert.True(secretLogs.GetProperty("total").GetInt32() >= 1);
        Assert.DoesNotContain("muonroi_0123", secretRaw);
        Assert.DoesNotContain("hunter2secret", secretRaw);
        Assert.DoesNotContain("hooks.slack.com", secretRaw);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz", secretRaw);

        var (_, _, csv) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs/export?format=csv&type=audit&q=P7B", token: token);
        Assert.Contains("timeUtc,level,source,action", csv);
        Assert.Contains("P7B page item", csv);
        Assert.DoesNotContain("hunter2secret", csv);
        Assert.DoesNotContain("should-not-appear", csv);

        var (_, _, jsonRaw) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs/export?format=json&type=audit&q=P7B%20page",
            token: token);
        using JsonDocument json = JsonDocument.Parse(jsonRaw);
        Assert.Equal(12, json.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(12, json.RootElement.GetProperty("exported").GetInt32());
        Assert.False(json.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task TenantIsolation_And_LoginAuditDurable()
    {
        string dbPath = NewDbPath();
        using var factory = new Factory(dbPath);
        HttpClient client = factory.CreateClient();
        (string tokenA, string tenantA) = await GuestAsync(client);
        (string tokenB, _) = await GuestAsync(client);

        var (_, logsB, _) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs?take=100&q={tenantA}", token: tokenB);
        Assert.Equal(0, logsB.GetProperty("total").GetInt32());
        var (_, _, exportB) = await SendAsync(client, HttpMethod.Get,
            $"/api/studio/logs/export?format=csv&q={tenantA}", token: tokenB);
        Assert.DoesNotContain(tenantA, exportB);

        // Failed login (unknown email) + successful host login are audited;
        // the unknown-email row is host-only, never in a shop's Nhật ký.
        var (failStatus, _, _) = await SendAsync(client, HttpMethod.Post,
            "/api/auth/login",
            new { email = "khong-ton-tai@p7b.local", password = "sai-mat-khau" });
        Assert.Equal(HttpStatusCode.Unauthorized, failStatus);
        var (hostStatus, hostBody, _) = await SendAsync(client, HttpMethod.Post,
            "/api/auth/login",
            new { email = "host@muonroi.com", password = "Host@12345" });
        Assert.Equal(HttpStatusCode.OK, hostStatus);
        string hostToken = hostBody.GetProperty("token").GetString()!;

        var (_, hostLogs, _) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs?type=audit&action=auth.login_failed", token: hostToken);
        Assert.True(hostLogs.GetProperty("total").GetInt32() >= 1);
        Assert.Contains(hostLogs.GetProperty("entries").EnumerateArray(), e =>
            e.GetProperty("level").GetString() == "Warning" &&
            e.GetProperty("actionLabelVi").GetString() == "Đăng nhập thất bại");
        var (_, hostLogin, _) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs?type=audit&action=auth.login", token: hostToken);
        Assert.True(hostLogin.GetProperty("total").GetInt32() >= 1);

        var (_, guestFail, _) = await SendAsync(client, HttpMethod.Get,
            "/api/studio/logs?type=audit&action=auth.login_failed", token: tokenA);
        Assert.Equal(0, guestFail.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task RetentionPrune_DeletesExpired_KeepsRecent()
    {
        string dbPath = NewDbPath();
        using var factory = new Factory(dbPath);
        HttpClient client = factory.CreateClient();
        (_, string tenantId) = await GuestAsync(client);
        using IServiceScope scope = factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SystemLogs.AddRange(
            new SystemLogEntry
            {
                TenantId = tenantId, Level = "Information", Category = "Test",
                Message = "P7B old system", CreatedAt = DateTime.UtcNow.AddDays(-91)
            },
            new SystemLogEntry
            {
                TenantId = tenantId, Level = "Information", Category = "Test",
                Message = "P7B recent system", CreatedAt = DateTime.UtcNow.AddDays(-1)
            });
        db.AuditLogs.AddRange(
            new AuditLog
            {
                Action = "workflow.publish", TenantId = tenantId,
                Details = "P7B old audit", CreatedAt = DateTime.UtcNow.AddDays(-366)
            },
            new AuditLog
            {
                Action = "workflow.publish", TenantId = tenantId,
                Details = "P7B recent audit", CreatedAt = DateTime.UtcNow.AddDays(-100)
            });
        await db.SaveChangesAsync();

        (int system, int audit) = await DurableLogWriter.PruneAsync(
            db, DateTime.UtcNow, systemRetentionDays: 90, auditRetentionDays: 365);
        Assert.True(system >= 1);
        Assert.True(audit >= 1);
        Assert.False(db.SystemLogs.Any(l => l.Message == "P7B old system"));
        Assert.True(db.SystemLogs.Any(l => l.Message == "P7B recent system"));
        Assert.False(db.AuditLogs.Any(a => a.Details == "P7B old audit"));
        Assert.True(db.AuditLogs.Any(a => a.Details == "P7B recent audit"));
    }

    [Theory]
    [InlineData("Information", "MuonroiRuleEngine.Api.Services.X", true)]
    [InlineData("Information", "Program", true)]
    [InlineData("Information", "Microsoft.AspNetCore.Hosting", false)]
    [InlineData("Warning", "Microsoft.AspNetCore.Hosting", true)]
    [InlineData("Error", "Microsoft.EntityFrameworkCore.Database.Command", false)]
    [InlineData("Debug", "MuonroiRuleEngine.Api.Services.X", false)]
    [InlineData("Trace", "Muonroi.Logging", false)]
    public void ShouldPersist_Policy(string level, string category, bool expected) =>
        Assert.Equal(expected, DurableLogWriter.ShouldPersist(level, category));
}
