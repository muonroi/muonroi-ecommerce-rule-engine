#pragma warning disable MBB001, MBB002 // tests: direct JsonSerializer use
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using MuonroiRuleEngine.Api.Domain;
using MuonroiRuleEngine.Api.Pdf;
using Xunit;

namespace MuonroiRuleEngine.Tests;

/// <summary>
/// Focus/realtime/barcode batch: Code128 + QR encoders (verified against
/// reference vectors), PDF blocks rendering real SVG, optimistic-concurrency
/// 409 on workflow save, and SignalR presence/run-progress per tenant.
/// </summary>
public sealed class BarcodeQrTests
{
    [Fact]
    public void Code128_Values_Checksum_And_Modules_Match_Reference()
    {
        // Reference widths cross-checked with bwip-js code128 for "ABC-123".
        Assert.Equal([104, 33, 34, 35, 13, 17, 18, 19, 70, 106],
            BarcodeSvg.Code128Values("ABC-123"));
        Assert.Equal(
            [2,1,1,2,1,4, 1,1,1,3,2,3, 1,3,1,1,2,3, 1,3,1,3,2,1, 1,2,2,1,3,2,
             1,2,3,2,2,1, 2,2,3,2,1,1, 2,2,1,1,3,2, 1,4,1,2,2,1, 2,3,3,1,1,1,2],
            BarcodeSvg.Code128Modules("ABC-123"));
        string svg = BarcodeSvg.Code128Svg("ABC-123");
        Assert.Contains("<svg", svg);
        Assert.Contains(">ABC-123</text>", svg);
    }

    [Fact]
    public void Code128_Rejects_NonAscii_And_Escapes_Caption()
    {
        Assert.Throws<ArgumentException>(() => BarcodeSvg.Code128Svg("Đơn-1"));
        Assert.Throws<ArgumentException>(() => BarcodeSvg.Code128Svg(""));
        string svg = BarcodeSvg.Code128Svg("<A&B>");
        Assert.Contains("&lt;A&amp;B&gt;", svg);
        Assert.DoesNotContain("<A&B>", svg);
    }

    [Fact]
    public void Qr_Hello_Matrix_Matches_Reference_Encoder()
    {
        // Reference matrix from the `qrcode` npm encoder (byte mode, EC-M);
        // our encoder must reproduce it exactly, including mask choice.
        string[] expected =
        [
            "111111101101001111111",
            "100000100110101000001",
            "101110100111101011101",
            "101110101001001011101",
            "101110101000101011101",
            "100000101011001000001",
            "111111101010101111111",
            "000000001111100000000",
            "100010111111011111001",
            "000111001011100101111",
            "101100101011001110010",
            "111001000100011010000",
            "001011100100111000110",
            "000000001110111001011",
            "111111101100110001010",
            "100000100001100100010",
            "101110101001001110101",
            "101110100001100001011",
            "101110100111001111000",
            "100000100100011000000",
            "111111101000111110101"
        ];
        BarcodeSvg.QrMatrix qr = BarcodeSvg.EncodeQr("HELLO");
        Assert.Equal(1, qr.Version);
        Assert.Equal(4, qr.Mask);
        for (int y = 0; y < qr.Size; y++)
        {
            string row = string.Concat(Enumerable.Range(0, qr.Size)
                .Select(x => qr.Modules[y, x] ? '1' : '0'));
            Assert.Equal(expected[y], row);
        }
    }

    [Fact]
    public void Qr_Longer_Payloads_Pick_Version_And_Reject_TooLong()
    {
        Assert.Equal(3, BarcodeSvg.EncodeQr("https://demo.muonroi.com/order/12345").Version);
        Assert.Equal(6, BarcodeSvg.EncodeQr(
            "https://demo.muonroi.com/pay?order=98765&amount=432.00&currency=USD&ref=MUONROI-2026-000123-XYZ").Version);
        Assert.Throws<ArgumentException>(() => BarcodeSvg.EncodeQr(new string('A', 300)));
        Assert.Throws<ArgumentException>(() => BarcodeSvg.EncodeQr(""));
        string svg = BarcodeSvg.QrSvg("HELLO", showCaption: true);
        Assert.Contains("<svg", svg);
        Assert.Contains(">HELLO</text>", svg);
    }

    [Fact]
    public void Pdf_Barcode_And_Qr_Blocks_Render_Real_Svg_With_Bound_Values()
    {
        var template = new PdfTemplate
        {
            Name = "test",
            Blocks =
            [
                new PdfBlock { Id = "b1", Type = "barcode", Text = "{{customer.id}}" },
                new PdfBlock { Id = "q1", Type = "qrCode", Text = "PAY {{order.total}}" },
                new PdfBlock { Id = "q2", Type = "qrPlaceholder", Text = "Quét mã {{order.total}}" },
                new PdfBlock { Id = "b2", Type = "barcode", Text = "Đơn hàng" }
            ]
        };
        var req = new PricingRequest
        {
            TenantId = "default",
            Customer = new CustomerInput { Id = "CUST-42", Name = "An", Tier = "vip" }
        };
        var res = new PricingResponse { Currency = "USD", GrandTotal = 432m, Decision = "approve" };
        var shop = new ShopSettings("default", "Muonroi Store", "#0c6b6b", "USD", 1000m, 0.4m, 60);
        string html = StudioPdfRenderer.BuildHtml(template, req, res, shop);
        Assert.Contains("<svg", html);
        Assert.Contains(">CUST-42</text>", html); // barcode caption = bound fact
        Assert.Contains("PAY 432.00 USD", html); // QR caption = substituted payload
        Assert.DoesNotContain("[ QR ]", html); // placeholder is a real QR now
        Assert.Contains("Mã vạch không tạo được", html); // non-ASCII barcode degrades gracefully
    }
}

public sealed class RealtimeApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient(
        new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { HandleCookies = false });

    private async Task<string> LoginAsync(string email, string password)
    {
        HttpResponseMessage res = await _client.PostAsJsonAsync("/api/auth/login",
            new { email, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string token, object? body = null)
    {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req);
    }

    private static object SimpleGraph() => JsonDocument.Parse("""
    {
      "workflow": "rt", "metadata": { "templateType": "automation" },
      "nodes": [
        { "id": "start", "type": "trigger", "label": "Bắt đầu", "order": 1,
          "config": { "triggerKind": "manual" } },
        { "id": "set", "type": "setField", "label": "Đặt tổng", "order": 2,
          "config": { "field": "total", "formula": "600" } },
        { "id": "end", "type": "end", "label": "Kết thúc", "order": 3, "config": {} }
      ],
      "edges": [
        { "from": "start", "to": "set", "kind": "dependsOn" },
        { "from": "set", "to": "end", "kind": "dependsOn" }
      ]
    }
    """).RootElement.Clone();

    [Fact]
    public async Task SaveWorkflow_StaleExpectedVersion_409_Then_Fresh_Save_Ok()
    {
        string token = await LoginAsync("demo@muonroi.com", "Demo@12345");
        string name = "RT conflict " + Guid.NewGuid().ToString("N")[..8];

        HttpResponseMessage first = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            token, new { tenantId = "default", name, status = "draft", graph = SimpleGraph() });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        int v1 = (await first.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("version").GetInt32();
        Assert.Equal(1, v1);

        // Editor that loaded v0 (or an older version) must not overwrite v1.
        HttpResponseMessage stale = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            token, new
            {
                tenantId = "default", name, status = "draft",
                graph = SimpleGraph(), expectedVersion = 0
            });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        JsonElement conflict = await stale.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("version-conflict", conflict.GetProperty("code").GetString());
        Assert.Equal(1, conflict.GetProperty("currentVersion").GetInt32());

        HttpResponseMessage fresh = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            token, new
            {
                tenantId = "default", name, status = "draft",
                graph = SimpleGraph(), expectedVersion = 1
            });
        Assert.Equal(HttpStatusCode.Created, fresh.StatusCode);
        Assert.Equal(2, (await fresh.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("version").GetInt32());
    }

    private HubConnection Connect(string token) =>
        new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/studio", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();

    private static async Task<JsonElement> WaitForAsync(
        TaskCompletionSource<JsonElement> tcs, string what)
    {
        Task done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(done == tcs.Task, $"Timed out waiting for {what}");
        return await tcs.Task;
    }

    [Fact]
    public async Task SignalR_Presence_SameTenant_And_RunProgress_And_WorkflowSaved()
    {
        string token = await LoginAsync("demo@muonroi.com", "Demo@12345");
        await using HubConnection a = Connect(token);
        await using HubConnection b = Connect(token);

        var presenceSeen = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        a.On<JsonElement>("presenceChanged", payload =>
        {
            if (payload.GetProperty("users").GetArrayLength() >= 2)
                presenceSeen.TrySetResult(payload);
        });
        var savedSeen = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        a.On<JsonElement>("workflowSaved", p => savedSeen.TrySetResult(p));
        var progress = new List<JsonElement>();
        var completedSeen = new TaskCompletionSource<JsonElement>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        a.On<JsonElement>("runProgress", p => { lock (progress) progress.Add(p); });
        a.On<JsonElement>("runCompleted", p => completedSeen.TrySetResult(p));

        await a.StartAsync();
        await b.StartAsync();
        JsonElement presence = await WaitForAsync(presenceSeen, "presenceChanged with 2 users");
        Assert.Equal("default", presence.GetProperty("tenantId").GetString());

        await b.InvokeAsync("SetPresence", "Quy trình RT", "editing");
        JsonElement snapshot = await a.InvokeAsync<JsonElement>("GetPresence");
        Assert.Contains(snapshot.GetProperty("users").EnumerateArray(),
            u => u.GetProperty("workflowName").GetString() == "Quy trình RT" &&
                 u.GetProperty("mode").GetString() == "editing");

        string name = "RT live " + Guid.NewGuid().ToString("N")[..8];
        HttpResponseMessage save = await SendAsync(HttpMethod.Post, "/api/studio/workflows",
            token, new { tenantId = "default", name, status = "draft", graph = SimpleGraph() });
        Assert.Equal(HttpStatusCode.Created, save.StatusCode);
        JsonElement saved = await WaitForAsync(savedSeen, "workflowSaved");
        Assert.Equal(name, saved.GetProperty("name").GetString());
        Assert.Equal(1, saved.GetProperty("version").GetInt32());

        HttpResponseMessage run = await SendAsync(HttpMethod.Post, "/api/studio/runs/manual",
            token, new
            {
                tenantId = "default", name, graph = SimpleGraph(),
                record = new Dictionary<string, object>()
            });
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        JsonElement completed = await WaitForAsync(completedSeen, "runCompleted");
        Assert.Equal(name, completed.GetProperty("workflowName").GetString());
        Assert.Equal("success", completed.GetProperty("status").GetString());
        lock (progress)
        {
            Assert.True(progress.Count >= 2, $"expected runProgress steps, got {progress.Count}");
            Assert.Contains(progress, p => p.GetProperty("nodeId").GetString() == "set");
        }
    }

    [Fact]
    public async Task SignalR_Anonymous_Connection_Is_Rejected()
    {
        await using HubConnection anon = Connect("");
        // Server aborts anonymous connections; Start or first invoke fails,
        // and no presence entry is created either way.
        Exception? error = null;
        try
        {
            await anon.StartAsync();
            await anon.InvokeAsync<JsonElement>("GetPresence");
        }
        catch (Exception ex) { error = ex; }
        Assert.NotNull(error);
    }
}
