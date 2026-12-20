using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiveExchangeRates.Models.Display;

/// <summary>
/// Zone catalog item returned by dbo.GetZones.
/// </summary>
public sealed record ZoneInfo(int ZoneId, string ZoneName);

/// <summary>
/// Public zone catalog response envelope.
/// </summary>
public sealed record ZoneListEnvelope(
    bool Success,
    DateTime FetchedAtUtc,
    IReadOnlyList<ZoneInfo> Zones);

/// <summary>
/// Per-currency margin/commission configuration row inside ZoneSettings.RateSettings.
/// </summary>
public sealed class ZoneRateSettingItem
{
    [JsonPropertyName("Symbol")]
    [JsonRequired]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("Commission")]
    [JsonRequired]
    public decimal Commission { get; set; }

    [JsonPropertyName("BIDMargin")]
    [JsonRequired]
    public decimal BidMargin { get; set; }

    [JsonPropertyName("ASKMargin")]
    [JsonRequired]
    public decimal AskMargin { get; set; }

    [JsonPropertyName("TTCommission")]
    [JsonRequired]
    public decimal TtCommission { get; set; }

    [JsonPropertyName("IsActive")]
    public bool IsActive { get; set; } = true;
}

/// <summary>
/// Accepts both SQL Server's canonical flat array ("RateSettings": [...]) and legacy nested
/// ("RateSettings": { "RateSettings": [...] }) JSON shapes on read, while preserving the
/// nested API response contract on write until frontend cutover completes.
/// </summary>
public sealed class ZoneRateSettingsContainerConverter : JsonConverter<ZoneRateSettingsContainer>
{
    public override ZoneRateSettingsContainer Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new ZoneRateSettingsContainer();
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var items = JsonSerializer.Deserialize<List<ZoneRateSettingItem>>(ref reader, options) ?? [];
            return new ZoneRateSettingsContainer { RateSettings = items };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            List<ZoneRateSettingItem>? items = null;
            var foundProperty = false;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (!foundProperty)
                    {
                        throw new JsonException("Nested RateSettings object is missing 'RateSettings' array.");
                    }

                    return new ZoneRateSettingsContainer { RateSettings = items ?? [] };
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new JsonException("Unexpected token inside RateSettings object.");
                }

                var propertyName = reader.GetString();
                if (!reader.Read())
                {
                    throw new JsonException("Unexpected end of JSON inside RateSettings object.");
                }

                if (string.Equals(propertyName, "RateSettings", StringComparison.OrdinalIgnoreCase))
                {
                    foundProperty = true;
                    items = reader.TokenType == JsonTokenType.Null
                        ? []
                        : JsonSerializer.Deserialize<List<ZoneRateSettingItem>>(ref reader, options) ?? [];
                }
                else
                {
                    reader.Skip();
                }
            }

            throw new JsonException("Unexpected end of JSON while reading RateSettings object.");
        }

        throw new JsonException("RateSettings must be either a JSON array or a nested object.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        ZoneRateSettingsContainer value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("RateSettings");
        JsonSerializer.Serialize(writer, value.RateSettings ?? [], options);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Container for RateSettings rows with flat/nested read compatibility.
/// </summary>
[JsonConverter(typeof(ZoneRateSettingsContainerConverter))]
public sealed class ZoneRateSettingsContainer
{
    [JsonPropertyName("RateSettings")]
    [JsonRequired]
    public List<ZoneRateSettingItem> RateSettings { get; set; } = [];
}

/// <summary>
/// Strongly typed ZoneSettings JSON document matching dbo.GetZoneSettingsByZoneid and dbo.UpdateSettingsByZoneid.
/// </summary>
public sealed class ZoneSettingsDocument
{
    [JsonPropertyName("BIDAED")]
    [JsonRequired]
    public decimal BidAed { get; set; }

    [JsonPropertyName("ASKAED")]
    [JsonRequired]
    public decimal AskAed { get; set; }

    [JsonPropertyName("BIDPKR")]
    [JsonRequired]
    public decimal BidPkr { get; set; }

    [JsonPropertyName("ASKPKR")]
    [JsonRequired]
    public decimal AskPkr { get; set; }

    [JsonPropertyName("TTRATE")]
    [JsonRequired]
    public decimal TtRate { get; set; }

    [JsonPropertyName("RateSettings")]
    [JsonRequired]
    public ZoneRateSettingsContainer RateSettings { get; set; } = new();
}

/// <summary>
/// Shared serializer options and helpers preserving exact SQL Server property casing when round-tripping ZoneSettings JSON.
/// </summary>
public static class ZoneSettingsJson
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Serializes a validated ZoneSettingsDocument in the flat-array SQL shape expected by
    /// dbo.UpdateSettingsByZoneid (OPENJSON [key] = 'RateSettings' AND [type] = 4).
    /// </summary>
    public static string SerializeForSql(ZoneSettingsDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var sqlPayload = new
        {
            BIDAED = document.BidAed,
            ASKAED = document.AskAed,
            BIDPKR = document.BidPkr,
            ASKPKR = document.AskPkr,
            TTRATE = document.TtRate,
            RateSettings = document.RateSettings?.RateSettings ?? []
        };

        return JsonSerializer.Serialize(sqlPayload, SerializerOptions);
    }
}
