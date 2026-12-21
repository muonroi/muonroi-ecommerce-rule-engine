using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Every timestamp the API returns is ISO-8601 UTC with an explicit "Z"
/// (audit log, credentials, PDF files, run history, billing, ...). EF
/// providers return stored UTC values with Kind=Unspecified (SQLite text /
/// Postgres timestamptz materialised without Kind), which System.Text.Json
/// would otherwise serialise with NO offset — ambiguous for clients in
/// other timezones. These converters treat Unspecified as UTC (the app
/// only ever stores UTC), convert Local to UTC, and always write the Z
/// suffix. Reading accepts any ISO offset and normalises to UTC.
/// </summary>
public sealed class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        string? raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return default;
        DateTimeOffset parsed = DateTimeOffset.Parse(raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return parsed.UtcDateTime;
    }

    public override void Write(Utf8JsonWriter writer, DateTime value,
        JsonSerializerOptions options)
    {
        DateTime utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            // Stored values are UTC by convention; EF just drops the Kind.
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        writer.WriteStringValue(utc.ToString("o", CultureInfo.InvariantCulture));
    }
}

/// <summary>DateTimeOffset twin: always normalised to UTC with Z.</summary>
public sealed class UtcDateTimeOffsetJsonConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader,
        Type typeToConvert, JsonSerializerOptions options)
    {
        string? raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return default;
        return DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value,
        JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString(
            "o", CultureInfo.InvariantCulture));
}
