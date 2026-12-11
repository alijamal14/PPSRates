using System.Text.RegularExpressions;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Interfaces;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Service layer validating parameters and fetching live exchange rates via <see cref="ILiveRatesRepository"/>.
/// </summary>
public sealed partial class LiveRatesService : ILiveRatesService
{
    private readonly ILiveRatesRepository _liveRatesRepository;
    private readonly ILogger<LiveRatesService> _logger;

    public LiveRatesService(
        ILiveRatesRepository liveRatesRepository,
        ILogger<LiveRatesService> logger)
    {
        _liveRatesRepository = liveRatesRepository ?? throw new ArgumentNullException(nameof(liveRatesRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, string?>? sanitizedParameters = null;

        if (parameters is { Count: > 0 })
        {
            var dict = new Dictionary<string, string?>(parameters.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in parameters)
            {
                if (string.IsNullOrWhiteSpace(key) || !SqlParameterNameRegex().IsMatch(key.Trim()))
                {
                    throw new ArgumentException($"Invalid stored procedure parameter name '{key}'.", nameof(parameters));
                }

                var normalizedName = key.Trim().TrimStart('@');
                dict[normalizedName] = value;
            }

            sanitizedParameters = dict;
        }

        _logger.LogInformation(
            "Executing read-only stored procedure GetLiveRates with {ParameterCount} parameter(s).",
            sanitizedParameters?.Count ?? 0);

        return await _liveRatesRepository.GetLiveRatesAsync(sanitizedParameters, cancellationToken);
    }

    [GeneratedRegex("^@?[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SqlParameterNameRegex();
}
