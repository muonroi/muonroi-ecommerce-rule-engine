using System.Diagnostics;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Logging.Abstractions;

namespace MuonroiRuleEngine.Api.Logging;

/// <summary>
/// Correlation id + structured HTTP request logging:
///  - X-Correlation-Id accepted from the caller or generated; echoed back.
///  - Pushed into Muonroi ambient execution context + IMLog scope so every
///    ECS line during the request carries trace.correlation_id.
///  - One Info line per request: method/path/status/durationMs
///    (/health at Debug to keep prod logs readable).
/// Never logs headers, bodies, query strings or secrets.
/// </summary>
public sealed class CorrelationMiddleware(
    RequestDelegate next,
    IMLog<CorrelationMiddleware> log,
    ISystemExecutionContextAccessor contextAccessor)
{
    public async Task InvokeAsync(HttpContext context)
    {
        string correlationId = context.Request.Headers["X-Correlation-Id"].ToString();
        if (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 64)
            correlationId = Guid.NewGuid().ToString("N");
        context.Response.Headers["X-Correlation-Id"] = correlationId;
        context.Items["CorrelationId"] = correlationId;

        contextAccessor.Set(new SystemExecutionContext(
            tenantId: null, userId: null, username: null,
            correlationId: correlationId, accessToken: null, apiKey: null,
            isAuthenticated: false, permissions: null, sourceType: "http"));

        using IMLogContextScope scope = log.BeginProperty("CorrelationId", correlationId);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await next(context);
        }
        finally
        {
            stopwatch.Stop();
            string path = context.Request.Path.Value ?? "";
            double durationMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1);
            if (path.Equals("/health", StringComparison.OrdinalIgnoreCase))
            {
                log.Debug("HTTP {Method} {Path} -> {StatusCode} in {DurationMs}ms",
                    context.Request.Method, path, context.Response.StatusCode, durationMs);
            }
            else if (context.Response.StatusCode >= 500)
            {
                log.Warn("HTTP {Method} {Path} -> {StatusCode} in {DurationMs}ms",
                    context.Request.Method, path, context.Response.StatusCode, durationMs);
            }
            else
            {
                log.Info("HTTP {Method} {Path} -> {StatusCode} in {DurationMs}ms",
                    context.Request.Method, path, context.Response.StatusCode, durationMs);
            }
            contextAccessor.Clear();
        }
    }
}
