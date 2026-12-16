namespace LiveExchangeRates.Models.Configuration;

/// <summary>
/// Configuration options for executing the read-only live rates stored procedure.
/// </summary>
public sealed class LiveRatesDatabaseOptions
{
    public const string SectionName = "LiveRatesDatabase";

    public string StoredProcedureName { get; set; } = "GetLiveRates";

    public string ZonesStoredProcedureName { get; set; } = "GetZones";

    public string LiveRatesByZoneStoredProcedureName { get; set; } = "GetLiveRatesByZoneid";

    public string ZoneSettingsStoredProcedureName { get; set; } = "GetZoneSettingsByZoneid";

    public string UpdateZoneSettingsStoredProcedureName { get; set; } = "UpdateSettingsByZoneid";

    public int DefaultZoneId { get; set; } = 1;

    public bool UseZoneRatesForDefaultDisplay { get; set; }

    public int CommandTimeoutSeconds { get; set; } = 30;
}
