using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.AspNetCore.Mvc;
using Muonroi.RuleEngine.Abstractions.Execution;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Idempotency-key support for the two money-moving POSTs a shop owner can
/// accidentally double-submit: publishing a wizard promotion and creating
/// (applying promotions to) an order in Dữ liệu.
///
/// The dedupe itself is core code: <see cref="IRuleIdempotencyStore"/>
/// (registered by AddRuleEngine, in-memory singleton) runs the work at
/// most once per scoped key; concurrent duplicates wait and receive the
/// stored result. This helper only adapts that to HTTP: the stored value
/// is the serialized JSON response, replayed byte-for-byte with an
/// <c>Idempotency-Replayed: true</c> header. Non-2xx outcomes are thrown
/// through the store so they are NOT stored — fixing the input (or quota)
/// and retrying with the same key really re-runs. Keys are opt-in via the
/// <c>Idempotency-Key</c> header; without one the request runs as before.
/// Note the store is single-process: a multi-instance deployment should
/// register a shared (DB/Redis) IRuleIdempotencyStore behind the same
/// interface, per the core contract.
/// </summary>
public static class IdempotentResponses
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "Idempotency-Replayed";

    /// <summary>Stored/replayed HTTP outcome (immutable, clone = identity).</summary>
    public sealed record Stored(int Status, string Json, string? Location);

    private sealed class FailureException(Stored stored) : Exception
    {
        public Stored Stored { get; } = stored;
    }

    // Match MVC's JsonOptions exactly (camelCase + UnicodeRanges.All
    // encoder): stored/replayed bodies must be byte-identical to what the
    // controller would have returned, Vietnamese text unescaped.
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        };

    /// <summary>The caller's key, or null when absent/blank. Throws
    /// <see cref="ArgumentException"/> with a Vietnamese message for a
    /// malformed key (callers turn it into a 400).</summary>
    public static string? KeyFrom(HttpContext http)
    {
        string? key = http.Request.Headers[HeaderName].FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(key)) return null;
        if (key.Length > 128 || key.Any(c => !(char.IsLetterOrDigit(c) ||
                c is '-' or '_' or '.' or ':')))
            throw new ArgumentException(
                "Khoá chống trùng (Idempotency-Key) chưa đúng: tối đa 128 ký tự, " +
                "chỉ gồm chữ, số, gạch ngang, gạch dưới, chấm hoặc hai chấm.");
        return key;
    }

    /// <summary>
    /// Runs <paramref name="work"/> at most once for
    /// <paramref name="scopedKey"/> (caller scopes by tenant + operation)
    /// and returns the stored outcome plus whether it was a replay.
    /// </summary>
    public static async Task<(Stored Stored, bool Replayed)> ExecuteOnceAsync(
        IRuleIdempotencyStore store, string scopedKey,
        Func<CancellationToken, Task<(int Status, object Payload, string? Location)>> work,
        CancellationToken ct)
    {
        try
        {
            RuleIdempotencyOutcome<Stored> outcome = await store.ExecuteOnceAsync(
                scopedKey,
                async token =>
                {
                    (int status, object payload, string? location) = await work(token);
                    var stored = new Stored(status,
                        JsonSerializer.Serialize(payload, JsonOptions), location);
                    // Errors are not stored: retrying after fixing the
                    // cause must re-run, not replay the failure.
                    if (status >= 400) throw new FailureException(stored);
                    return stored;
                },
                clone: stored => stored,
                ct);
            return (outcome.Result, outcome.WasReplayed);
        }
        catch (FailureException failure)
        {
            return (failure.Stored, false);
        }
    }

    /// <summary>Serializes a fresh (non-idempotent) outcome the same way
    /// a stored one is rendered, so both paths return identical JSON.</summary>
    public static Stored From(int status, object payload, string? location) =>
        new(status, JsonSerializer.Serialize(payload, JsonOptions), location);

    /// <summary>Renders a stored outcome as the HTTP response, marking
    /// replays so the UI can tell the owner nothing ran twice.</summary>
    public static IActionResult ToResult(
        ControllerBase controller, Stored stored, bool replayed)
    {
        if (stored.Location is not null)
            controller.Response.Headers.Location = stored.Location;
        controller.Response.Headers[ReplayedHeaderName] =
            replayed ? "true" : "false";
        return new ContentResult
        {
            StatusCode = stored.Status,
            Content = stored.Json,
            ContentType = "application/json; charset=utf-8"
        };
    }
}
