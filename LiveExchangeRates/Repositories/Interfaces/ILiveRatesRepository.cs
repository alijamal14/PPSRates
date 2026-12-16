using LiveExchangeRates.Models.Display;

namespace LiveExchangeRates.Repositories.Interfaces;

/// <summary>
/// SQL Server repository contract for retrieving live rates, zone catalogs, and zone pricing settings.
/// </summary>
public interface ILiveRatesRepository
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesByZoneAsync(
        int zoneId,
        CancellationToken cancellationToken = default);

    Task<string?> GetZoneSettingsJsonAsync(int zoneId, CancellationToken cancellationToken = default);

    Task UpdateZoneSettingsJsonAsync(
        int zoneId,
        string zoneSettingsJson,
        CancellationToken cancellationToken = default);
}
