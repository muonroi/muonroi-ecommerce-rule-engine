using System.Text.Json;
using MuonroiRuleEngine.Api.Data;
using MuonroiRuleEngine.Api.Domain;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Server-side secret hygiene for workflow graphs. A graph may carry real
/// secrets in node config (the webhook-trigger "secret", or a literal
/// Authorization / X-Api-Key line in an http-request "headers" config).
/// Those values must never leave the server in a DTO, JSON view/export or
/// clone response, so every graph handed to a client passes through
/// <see cref="Redact"/> first: secret values become <see cref="Mask"/>.
///
/// Round-trip contract: when a client saves a graph whose secret is still
/// <see cref="Mask"/> (it opened a saved workflow and did not touch the
/// secret field), <see cref="RestoreMasked"/> puts the previously stored
/// value back — saving an unrelated edit never wipes or rotates the secret.
/// Typing a new value rotates it; clearing the field removes it. A mask
/// with no previous value (brand-new workflow, clone, import) becomes
/// empty, never a literal mask-as-secret.
///
/// Clones (<see cref="ClearSecrets"/>) do not inherit secrets at all: the
/// copy gets its own webhook URL and the owner sets a fresh secret, so
/// sharing/rotating one workflow's secret never silently affects another.
/// Credential *references* (credentialId, smtpCredentialId, …) are ids,
/// not secrets, and are never masked. Header values that are templates
/// ({{env:NAME}} / {{fact}}) carry no literal secret and stay visible.
/// </summary>
public static class GraphSecretRedactor
{
    /// <summary>What clients see instead of a stored secret. The frontend
    /// uses the same literal to recognise "secret is set, value hidden".</summary>
    public const string Mask = "••••••••";

    private static readonly string[] SensitiveHeaderNames =
    [
        "authorization", "proxy-authorization", "x-api-key", "api-key",
        "x-auth-token", "x-webhook-secret", "cookie"
    ];

    /// <summary>Config keys whose value is a secret. Ids that merely point
    /// at a vault credential (…Id) are references, not secret material.</summary>
    public static bool IsSecretConfigKey(string key) =>
        !key.EndsWith("Id", StringComparison.OrdinalIgnoreCase) &&
        WorkflowRunService.IsSecretKey(key);

    private static string? ConfigString(WorkflowNode node, string key) =>
        node.Config.TryGetValue(key, out JsonElement v) &&
        v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static void SetConfigString(WorkflowNode node, string key, string value) =>
        node.Config[key] = JsonSerializer.SerializeToElement(value, SeedData.JsonOptions);

    /// <summary>Deep copy with every secret value replaced by <see cref="Mask"/>.</summary>
    public static WorkflowGraph Redact(WorkflowGraph graph)
    {
        WorkflowGraph copy = JsonSerializer.Deserialize<WorkflowGraph>(
            JsonSerializer.Serialize(graph, SeedData.JsonOptions), SeedData.JsonOptions)
            ?? new WorkflowGraph();
        foreach (WorkflowNode node in copy.Nodes ?? [])
        {
            foreach (string key in node.Config.Keys.ToList())
            {
                string? value = ConfigString(node, key);
                if (string.IsNullOrEmpty(value)) continue;
                if (IsSecretConfigKey(key))
                    SetConfigString(node, key, Mask);
                else if (key.Equals("headers", StringComparison.OrdinalIgnoreCase))
                    SetConfigString(node, key, MapHeaderLines(value,
                        (name, headerValue) => IsSensitiveHeader(name, headerValue)
                            ? Mask : headerValue));
            }
        }
        return copy;
    }

    /// <summary>Redacted graph straight from stored JSON, for DTOs. Falls
    /// back to an empty object rather than ever echoing unparseable raw
    /// graph JSON (which could contain a secret).</summary>
    public static JsonElement RedactJson(string graphJson)
    {
        try
        {
            WorkflowGraph? graph = JsonSerializer.Deserialize<WorkflowGraph>(
                graphJson, SeedData.JsonOptions);
            if (graph is not null)
                return JsonSerializer.SerializeToElement(Redact(graph), SeedData.JsonOptions);
        }
        catch (JsonException) { /* fall through to empty graph */ }
        return JsonSerializer.SerializeToElement(new WorkflowGraph(), SeedData.JsonOptions);
    }

    /// <summary>
    /// In-place: replace mask placeholders in <paramref name="incoming"/>
    /// with the matching stored value from <paramref name="previous"/>
    /// (same node id + config key), or empty when there is none. Real new
    /// values and intentional clears pass through untouched.
    /// </summary>
    public static void RestoreMasked(WorkflowGraph incoming, WorkflowGraph? previous)
    {
        foreach (WorkflowNode node in incoming.Nodes ?? [])
        {
            WorkflowNode? before = previous?.Nodes?
                .FirstOrDefault(n => n.Id == node.Id);
            foreach (string key in node.Config.Keys.ToList())
            {
                string? value = ConfigString(node, key);
                if (value is null) continue;
                if (IsSecretConfigKey(key) && value == Mask)
                {
                    SetConfigString(node, key,
                        (before is null ? null : ConfigString(before, key)) ?? "");
                }
                else if (key.Equals("headers", StringComparison.OrdinalIgnoreCase) &&
                         value.Contains(Mask, StringComparison.Ordinal))
                {
                    string? beforeHeaders = before is null
                        ? null : ConfigString(before, key);
                    SetConfigString(node, key, MapHeaderLines(value, (name, headerValue) =>
                        headerValue == Mask
                            ? FindHeaderValue(beforeHeaders, name) ?? ""
                            : headerValue));
                }
            }
        }
    }

    /// <summary>In-place: remove every secret value (used for clones).
    /// Returns true when the graph actually carried a secret, so the UI
    /// can tell the owner to set a fresh one on the copy.</summary>
    public static bool ClearSecrets(WorkflowGraph graph)
    {
        bool hadSecret = false;
        foreach (WorkflowNode node in graph.Nodes ?? [])
        {
            foreach (string key in node.Config.Keys.ToList())
            {
                string? value = ConfigString(node, key);
                if (string.IsNullOrEmpty(value)) continue;
                if (IsSecretConfigKey(key))
                {
                    hadSecret = true;
                    SetConfigString(node, key, "");
                }
                else if (key.Equals("headers", StringComparison.OrdinalIgnoreCase))
                {
                    SetConfigString(node, key, MapHeaderLines(value, (name, headerValue) =>
                    {
                        if (!IsSensitiveHeader(name, headerValue)) return headerValue;
                        hadSecret = true;
                        return "";
                    }));
                }
            }
        }
        return hadSecret;
    }

    private static bool IsSensitiveHeader(string name, string value) =>
        !string.IsNullOrEmpty(value) &&
        !value.Contains("{{", StringComparison.Ordinal) &&
        SensitiveHeaderNames.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Rewrite "Name: value" header lines, preserving lines that
    /// are not headers. A mapped value of "" drops the value, keeping
    /// "Name:" so the owner sees a header still needs its key.</summary>
    private static string MapHeaderLines(
        string headers, Func<string, string, string> map)
    {
        string[] lines = headers.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            string mapped = map(name, value);
            if (mapped != value)
                lines[i] = mapped.Length == 0 ? $"{name}:" : $"{name}: {mapped}";
        }
        return string.Join("\n", lines);
    }

    private static string? FindHeaderValue(string? headers, string name)
    {
        if (string.IsNullOrEmpty(headers)) return null;
        foreach (string line in headers.Replace("\r\n", "\n").Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            if (line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }
        return null;
    }
}
