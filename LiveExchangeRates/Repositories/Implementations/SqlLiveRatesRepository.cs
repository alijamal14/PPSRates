using System.Data;
using System.Data.Common;
using System.Globalization;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Repositories.Implementations;

/// <summary>
/// SQL Server repository executing the live rates, zone catalog, and zone settings stored procedures.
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
        await using var command = CreateStoredProcedureCommand(connection, _options.StoredProcedureName);

        if (parameters is not null)
        {
            foreach (var (name, value) in parameters)
            {
                AddParameter(command, name, value);
            }
        }

        return await ReadRowsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ZonesStoredProcedureName))
        {
            throw new InvalidOperationException("LiveRatesDatabase:ZonesStoredProcedureName must be configured.");
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = CreateStoredProcedureCommand(connection, _options.ZonesStoredProcedureName);

        var rows = await ReadRowsAsync(command, cancellationToken);
        var zones = new List<ZoneInfo>(rows.Count);
        foreach (var row in rows)
        {
            if (!row.TryGetValue("ZoneID", out var rawId) || rawId is null) continue;
            if (!int.TryParse(Convert.ToString(rawId, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var zoneId) || zoneId <= 0)
            {
                continue;
            }

            row.TryGetValue("ZoneName", out var rawName);
            var zoneName = Convert.ToString(rawName, CultureInfo.InvariantCulture)?.Trim();
            if (string.IsNullOrWhiteSpace(zoneName))
            {
                zoneName = $"Zone {zoneId}";
            }

            zones.Add(new ZoneInfo(zoneId, zoneName));
        }

        return zones.OrderBy(z => z.ZoneId).ToArray();
    }

    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesByZoneAsync(
        int zoneId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.LiveRatesByZoneStoredProcedureName))
        {
            throw new InvalidOperationException("LiveRatesDatabase:LiveRatesByZoneStoredProcedureName must be configured.");
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = CreateStoredProcedureCommand(connection, _options.LiveRatesByZoneStoredProcedureName);
        AddIntParameter(command, "@ZoneId", zoneId);

        return await ReadRowsAsync(command, cancellationToken);
    }

    public async Task<string?> GetZoneSettingsJsonAsync(int zoneId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ZoneSettingsStoredProcedureName))
        {
            throw new InvalidOperationException("LiveRatesDatabase:ZoneSettingsStoredProcedureName must be configured.");
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = CreateStoredProcedureCommand(connection, _options.ZoneSettingsStoredProcedureName);
        AddIntParameter(command, "@ZoneId", zoneId);

        var rows = await ReadRowsAsync(command, cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        var row = rows[0];
        if (row.TryGetValue("ZoneSettings", out var rawSettings) && rawSettings is not null)
        {
            var str = Convert.ToString(rawSettings, CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(str) ? null : str;
        }

        var firstValue = row.Values.FirstOrDefault();
        if (firstValue is null)
        {
            return null;
        }

        var fallbackStr = Convert.ToString(firstValue, CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(fallbackStr) ? null : fallbackStr;
    }

    public async Task UpdateZoneSettingsJsonAsync(
        int zoneId,
        string zoneSettingsJson,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.UpdateZoneSettingsStoredProcedureName))
        {
            throw new InvalidOperationException("LiveRatesDatabase:UpdateZoneSettingsStoredProcedureName must be configured.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(zoneSettingsJson);

        await using var connection = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var command = CreateStoredProcedureCommand(connection, _options.UpdateZoneSettingsStoredProcedureName);
        AddIntParameter(command, "@ZoneId", zoneId);
        AddStringParameter(command, "@ZoneSettings", zoneSettingsJson);

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private DbCommand CreateStoredProcedureCommand(DbConnection connection, string storedProcedureName)
    {
        var command = connection.CreateCommand();
        command.CommandText = storedProcedureName.Trim();
        command.CommandType = CommandType.StoredProcedure;
        command.CommandTimeout = _options.CommandTimeoutSeconds > 0 ? _options.CommandTimeoutSeconds : 30;
        return command;
    }

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadRowsAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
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

    private static void AddIntParameter(DbCommand command, string name, int value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.Int32;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static void AddStringParameter(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
