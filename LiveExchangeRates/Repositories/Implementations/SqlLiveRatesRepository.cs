using System.Data;
using System.Data.Common;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Repositories.Implementations;

/// <summary>
/// Read-only SQL Server repository that executes the configured GetLiveRates stored procedure without modifying database state.
/// </summary>
public sealed class SqlLiveRatesRepository : ILiveRatesRepository
{
    private readonly ISqlConnectionFactory _connectionFactory;
    private readonly LiveRatesDatabaseOptions _options;

    public SqlLiveRatesRepository(
        ISqlConnectionFactory connectionFactory,
        IOptions<LiveRatesDatabaseOptions> options)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.StoredProcedureName))
        {
            throw new InvalidOperationException("LiveRatesDatabase:StoredProcedureName must be configured.");
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        command.CommandText = _options.StoredProcedureName.Trim();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = _options.CommandTimeoutSeconds > 0 ? _options.CommandTimeoutSeconds : 30;

        if (parameters is not null)
        {
            foreach (var (name, value) in parameters)
            {
                AddParameter(command, name, value);
            }
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                var columnName = reader.GetName(i);
                var columnValue = await reader.IsDBNullAsync(i, cancellationToken)
                    ? null
                    : reader.GetValue(i);
                row[columnName] = columnValue;
            }

            rows.Add(row);
        }

        return rows;
    }

    private static void AddParameter(DbCommand command, string name, string? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name.StartsWith('@') ? name : $"@{name}";
        parameter.Value = value is null ? DBNull.Value : value;
        command.Parameters.Add(parameter);
    }
}
