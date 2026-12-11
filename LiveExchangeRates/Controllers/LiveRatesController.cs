using LiveExchangeRates.Models.Common;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace LiveExchangeRates.Controllers;

/// <summary>
/// Read-only MVC API Controller that retrieves live exchange rates from the DBRatesLiveApi GetLiveRates stored procedure.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Produces("application/json")]
public sealed class LiveRatesController : ControllerBase
{
    private readonly ILiveRatesService _liveRatesService;

    public LiveRatesController(ILiveRatesService liveRatesService)
    {
        _liveRatesService = liveRatesService ?? throw new ArgumentNullException(nameof(liveRatesService));
    }

    /// <summary>
    /// Executes the read-only GetLiveRates stored procedure and returns all rows.
    /// Optional query parameters are forwarded as stored procedure parameters if provided.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<IReadOnlyDictionary<string, object?>>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ApiResponse<IReadOnlyList<IReadOnlyDictionary<string, object?>>>>> GetLiveRates(
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string?>? parameters = null;

        if (Request?.Query is { Count: > 0 } query)
        {
            var dict = new Dictionary<string, string?>(query.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in query)
            {
                dict[pair.Key] = pair.Value.Count > 0 ? pair.Value.ToString() : null;
            }

            parameters = dict;
        }

        var rates = await _liveRatesService.GetLiveRatesAsync(parameters, cancellationToken);
        return Ok(ApiResponse<IReadOnlyList<IReadOnlyDictionary<string, object?>>>.Ok(
            rates,
            "Live rates retrieved successfully from GetLiveRates."));
    }
}
