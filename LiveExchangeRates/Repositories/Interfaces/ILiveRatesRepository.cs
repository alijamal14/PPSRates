namespace LiveExchangeRates.Repositories.Interfaces;

/// <summary>
/// Read-only repository contract for retrieving live rates from the database stored procedure.
/// </summary>
public interface ILiveRatesRepository
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default);
}
