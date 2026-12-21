using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Executes the Studio "http-request" node for real, with an SSRF guard fit
/// for a public demo:
///  - only http/https; localhost / *.local blocked by name;
///  - the host is resolved and EVERY resolved address must be public
///    (private, loopback, link-local incl. cloud metadata 169.254.169.254,
///    CGNAT, documentation and reserved ranges are blocked);
///  - redirects are followed manually (max 3) and re-validated per hop;
///  - response body read is capped; stored body truncated to 8 KB.
/// Config flag HttpNode:AllowPrivateTargets=true disables the address guard
/// for local development/tests only. Known residual risk: DNS rebinding
/// between validation and connect (TOCTOU) — acceptable for the demo,
/// documented in README; production should pin the validated IP.
/// Header values may use {{env:NAME}} resolved server-side; env values are
/// never written to workflow JSON or run history (display URLs mask them).
/// </summary>
public sealed partial class HttpNodeExecutor
{
    public const string ClientName = "studio-http-node";
    private const int MaxRedirects = 3;
    private const int MaxBodyReadBytes = 64 * 1024;
    public const int MaxStoredBodyChars = 8 * 1024;

    private readonly IHttpClientFactory _factory;
    private readonly bool _allowPrivateTargets;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    private readonly Muonroi.Logging.Abstractions.IMLog<HttpNodeExecutor>? _log;

    public HttpNodeExecutor(IHttpClientFactory factory, IConfiguration configuration,
        Muonroi.Logging.Abstractions.IMLog<HttpNodeExecutor>? log = null)
        : this(factory,
               configuration.GetValue<bool>("HttpNode:AllowPrivateTargets"),
               static (host, ct) => Dns.GetHostAddressesAsync(host, ct))
    {
        _log = log;
    }

    public HttpNodeExecutor(IHttpClientFactory factory, bool allowPrivateTargets,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        _factory = factory;
        _allowPrivateTargets = allowPrivateTargets;
        _resolve = resolve;
    }

    public sealed record Result(
        bool Success, int? StatusCode, string Body, string? Error, int Attempts, string DisplayUrl);

    public sealed record NodeConfig(
        string Method, string Url, string? Headers, string? Body,
        int TimeoutSeconds, int Retry, bool ContinueOnError,
        // Vault credential header (name, value) applied after configured
        // headers so the credential wins on a name clash. The value is a
        // secret: it is only ever written into the outgoing request, never
        // logged, returned, or stored in run history.
        (string Name, string Value)? CredentialHeader = null);

    public async Task<Result> ExecuteAsync(
        NodeConfig config, IReadOnlyDictionary<string, object?> facts, CancellationToken ct)
    {
        string method = (config.Method ?? "GET").Trim().ToUpperInvariant();
        if (method is not ("GET" or "POST" or "PUT" or "DELETE" or "PATCH"))
            return new(false, null, "", $"Phương thức HTTP '{config.Method}' không được hỗ trợ.", 0, "");
        string url = Substitute(config.Url ?? "", facts, maskEnv: false);
        string displayUrl = Substitute(config.Url ?? "", facts, maskEnv: true);
        if (string.IsNullOrWhiteSpace(url))
            return new(false, null, "", "Bước gọi API chưa có địa chỉ URL. Hãy bấm vào bước và nhập URL.", 0, displayUrl);

        int retries = Math.Clamp(config.Retry, 0, 3);
        int timeout = Math.Clamp(config.TimeoutSeconds <= 0 ? 15 : config.TimeoutSeconds, 1, 30);
        Result? last = null;
        for (int attempt = 1; attempt <= retries + 1; attempt++)
        {
            last = await SendOnceAsync(method, url, displayUrl, config, facts, timeout, attempt, ct);
            bool retryable = last.StatusCode is null || last.StatusCode >= 500;
            if (last.Success || !retryable || attempt > retries) return last;
            await Task.Delay(Math.Min(300 * (1 << (attempt - 1)), 2000), ct);
        }
        return last!;
    }

    private async Task<Result> SendOnceAsync(
        string method, string url, string displayUrl, NodeConfig config,
        IReadOnlyDictionary<string, object?> facts, int timeoutSeconds, int attempt, CancellationToken ct)
    {
        string currentUrl = url;
        string currentMethod = method;
        string? body = currentMethod is "POST" or "PUT" or "PATCH"
            ? Substitute(config.Body ?? "", facts, maskEnv: false)
            : null;

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            string? guardError = await ValidateTargetAsync(currentUrl, ct);
            if (guardError is not null)
            {
                _log?.Warn("HTTP node call blocked by SSRF guard: {Method} host {Host}",
                    currentMethod,
                    Uri.TryCreate(currentUrl, UriKind.Absolute, out Uri? blockedUri) ? blockedUri.Host : "(invalid)");
                return new(false, null, "", guardError, attempt, displayUrl);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(currentMethod), currentUrl);
                ApplyHeaders(request, config.Headers, facts);
                if (config.CredentialHeader is { } credentialHeader)
                {
                    request.Headers.Remove(credentialHeader.Name);
                    try
                    {
                        request.Headers.TryAddWithoutValidation(
                            credentialHeader.Name, credentialHeader.Value);
                    }
                    catch { /* invalid credential header: skip rather than crash */ }
                }
                if (body is not null)
                {
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
                HttpClient client = _factory.CreateClient(ClientName);
                using HttpResponseMessage response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                int status = (int)response.StatusCode;

                if (status is 301 or 302 or 303 or 307 or 308 &&
                    response.Headers.Location is { } location)
                {
                    if (hop == MaxRedirects)
                        return new(false, status, "",
                            "API chuyển hướng quá nhiều lần (tối đa 3).", attempt, displayUrl);
                    currentUrl = new Uri(new Uri(currentUrl), location).ToString();
                    if (status == 303 || (status is 301 or 302 && currentMethod == "POST"))
                    {
                        currentMethod = "GET";
                        body = null;
                    }
                    continue;
                }

                string responseBody = await ReadCappedAsync(response, timeoutCts.Token);
                bool ok = status is >= 200 and <= 299;
                // Host only — never URL path/query, headers, body or secrets.
                _log?.Info("HTTP node call {Method} host {Host} -> {StatusCode} (attempt {Attempt})",
                    currentMethod, new Uri(currentUrl).Host, status, attempt);
                return new(ok, status, Truncate(responseBody),
                    ok ? null : $"API trả lỗi HTTP {status}.", attempt, displayUrl);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(false, null, "",
                    $"Gọi API quá {timeoutSeconds} giây không phản hồi (timeout).", attempt, displayUrl);
            }
            catch (HttpRequestException ex)
            {
                return new(false, null, "",
                    $"Không gọi được API: {ex.Message}", attempt, displayUrl);
            }
            catch (UriFormatException)
            {
                return new(false, null, "",
                    "Địa chỉ URL của bước gọi API không hợp lệ.", attempt, displayUrl);
            }
        }
        return new(false, null, "", "Gọi API thất bại.", attempt, displayUrl);
    }

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxBodyReadBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0) break;
            total += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    public static string Truncate(string value) =>
        value.Length <= MaxStoredBodyChars ? value : value[..MaxStoredBodyChars] + "…(đã cắt ngắn)";

    private void ApplyHeaders(HttpRequestMessage request, string? headersText,
        IReadOnlyDictionary<string, object?> facts)
    {
        if (string.IsNullOrWhiteSpace(headersText)) return;
        foreach (string line in headersText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim();
            string value = Substitute(line[(colon + 1)..].Trim(), facts, maskEnv: false);
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            try { request.Headers.TryAddWithoutValidation(name, value); }
            catch { /* invalid header name/value: skip rather than crash the run */ }
        }
    }

    // ── SSRF guard ───────────────────────────────────────────────────────────
    /// <summary>Returns a Vietnamese error when the target must be blocked, else null.</summary>
    public async Task<string?> ValidateTargetAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return "Địa chỉ URL của bước gọi API không hợp lệ.";
        if (uri.Scheme is not ("http" or "https"))
            return "Bước gọi API chỉ hỗ trợ địa chỉ http:// hoặc https://.";
        if (_allowPrivateTargets) return null;

        string host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return BlockedMessage(host);

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            addresses = [literal];
        }
        else
        {
            try { addresses = await _resolve(host, ct); }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return $"Không tìm thấy địa chỉ máy chủ '{host}' (DNS). Hãy kiểm tra lại URL.";
            }
            if (addresses.Length == 0)
                return $"Không tìm thấy địa chỉ máy chủ '{host}' (DNS). Hãy kiểm tra lại URL.";
        }
        return addresses.Any(a => !IsPublicAddress(a)) ? BlockedMessage(host) : null;
    }

    private static string BlockedMessage(string host) =>
        $"Đã chặn gọi tới '{host}' vì đây là địa chỉ nội bộ/riêng tư (bảo vệ SSRF). " +
        "Hãy dùng URL công khai, hoặc bật HttpNode:AllowPrivateTargets khi chạy local.";

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
                return false;
            byte[] b = address.GetAddressBytes();
            if (b.All(x => x == 0)) return false;                       // ::
            if ((b[0] & 0xfe) == 0xfc) return false;                    // fc00::/7 unique-local
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // 2001:db8::/32 doc
            return true;
        }
        byte[] v4 = address.GetAddressBytes();
        return v4[0] switch
        {
            0 => false,                                   // 0.0.0.0/8
            10 => false,                                  // private
            127 => false,                                 // loopback
            169 => v4[1] != 254,                          // link-local / cloud metadata
            172 => v4[1] is < 16 or > 31,                 // 172.16/12 private
            192 => !(v4[1] == 168 ||                     // private
                     (v4[1] == 0 && v4[2] == 0) ||        // 192.0.0/24
                     (v4[1] == 0 && v4[2] == 2) ||        // 192.0.2/24 TEST-NET-1
                     (v4[1] == 88 && v4[2] == 99)),      // 192.88.99/24 deprecated relay
            198 => !(v4[1] is 18 or 19 ||                // benchmarking 198.18/15
                     (v4[1] == 51 && v4[2] == 100)),      // 198.51.100/24 TEST-NET-2
            203 => !(v4[1] == 0 && v4[2] == 113),         // 203.0.113/24 TEST-NET-3
            100 => v4[1] is < 64 or > 127,                // 100.64/10 CGNAT
            >= 224 => false,                              // multicast + reserved
            _ => true
        };
    }

    // ── {{fact}} / {{env:NAME}} substitution ────────────────────────────────
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_:\.\-]+)\s*\}\}")]
    private static partial Regex PlaceholderRegex();

    public static string Substitute(
        string template, IReadOnlyDictionary<string, object?> facts, bool maskEnv)
    {
        if (string.IsNullOrEmpty(template)) return template;
        return PlaceholderRegex().Replace(template, match =>
        {
            string key = match.Groups[1].Value;
            if (key.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
            {
                if (maskEnv) return "***";
                return Environment.GetEnvironmentVariable(key[4..]) ?? "";
            }
            foreach ((string factKey, object? value) in facts)
                if (string.Equals(factKey, key, StringComparison.OrdinalIgnoreCase))
                    return FormatFact(value);
            return "";
        });
    }

    private static string FormatFact(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        decimal d => d.ToString(CultureInfo.InvariantCulture),
        JsonElement je => je.ValueKind == JsonValueKind.String
            ? je.GetString() ?? "" : je.GetRawText(),
        _ => value.ToString() ?? ""
    };

    /// <summary>Flatten a JSON object response into http_&lt;field&gt; facts (top level only).</summary>
    public static void FlattenJsonResponse(string body, Dictionary<string, object?> facts)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                string safe = Regex.Replace(prop.Name, "[^A-Za-z0-9_]", "_");
                facts["http_" + safe] = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number => prop.Value.TryGetDecimal(out decimal d) ? d : (object?)prop.Value.GetRawText(),
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null => null,
                    _ => prop.Value.GetRawText()
                };
            }
        }
        catch (JsonException) { /* non-JSON body stays in httpBody only */ }
    }
}
