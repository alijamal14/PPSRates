namespace LiveExchangeRates.Services.Interfaces;

/// <summary>
/// Business logic contract for retrieving live exchange rates from the DBRatesLiveApi stored procedure.
/// </summary>
public interface ILiveRatesService
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default);
}
