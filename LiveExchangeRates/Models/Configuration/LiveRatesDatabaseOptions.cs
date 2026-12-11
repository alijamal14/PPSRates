namespace LiveExchangeRates.Models.Configuration;

/// <summary>
/// Configuration options for executing the read-only live rates stored procedure.
/// </summary>
public sealed class LiveRatesDatabaseOptions
{
    public const string SectionName = "LiveRatesDatabase";

    public string StoredProcedureName { get; set; } = "GetLiveRates";

    public int CommandTimeoutSeconds { get; set; } = 30;
}
