using System.Data;
using System.Data.Common;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Auth;

public sealed class SqlIpBanService : IIpBanService
{
    private readonly ISqlConnectionFactory _connectionFactory;
    private readonly LiveDisplayOptions _options;

    public SqlIpBanService(
        ISqlConnectionFactory connectionFactory,
        IOptions<LiveDisplayOptions> options)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<IpBanStatus> GetStatusAsync(string clientIp, CancellationToken cancellationToken = default)
    {
        if (!_options.IpBanEnabled || string.IsNullOrWhiteSpace(clientIp) ||
            string.Equals(clientIp, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return new IpBanStatus(false, null);
        }

        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "auth.IpBan_GetStatus";
        command.CommandType = CommandType.StoredProcedure;
        AddParam(command, "@ClientIp", clientIp.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new IpBanStatus(false, null);

        var isBanned = reader.GetBoolean(reader.GetOrdinal("IsBanned"));
        var retryOrd = reader.GetOrdinal("RetryAfterSeconds");
        var retryAfterSeconds = reader.IsDBNull(retryOrd) ? (int?)null : reader.GetInt32(retryOrd);
        var countOrd = reader.GetOrdinal("FailedAttemptCount");
        var count = reader.IsDBNull(countOrd) ? 0 : reader.GetInt32(countOrd);
        var reasonOrd = reader.GetOrdinal("LastReason");
        var reason = reader.IsDBNull(reasonOrd) ? null : reader.GetString(reasonOrd);

        TimeSpan? retryAfter = null;
        if (retryAfterSeconds is > 0)
            retryAfter = TimeSpan.FromSeconds(retryAfterSeconds.Value);

        return new IpBanStatus(isBanned, retryAfter, count, reason);
    }

    public async Task RecordFailedAttemptAsync(
        string clientIp,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (!_options.IpBanEnabled || string.IsNullOrWhiteSpace(clientIp) ||
            string.Equals(clientIp, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var connection = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "auth.IpBan_RecordFailure";
        command.CommandType = CommandType.StoredProcedure;
        AddParam(command, "@ClientIp", clientIp.Trim());
        AddParam(command, "@MaxFailedAttempts", Math.Max(1, _options.IpBanMaxFailedAttempts));
        AddParam(command, "@BanDurationMinutes", Math.Max(1, _options.IpBanDurationMinutes));
        AddParam(command, "@AttemptWindowMinutes", Math.Max(1, _options.IpBanAttemptWindowMinutes));
        AddParam(command, "@Reason", (object?)reason ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearFailuresAsync(string clientIp, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientIp) ||
            string.Equals(clientIp, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var connection = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "auth.IpBan_Clear";
        command.CommandType = CommandType.StoredProcedure;
        AddParam(command, "@ClientIp", clientIp.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<IpBanListEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "auth.IpBan_List";
        command.CommandType = CommandType.StoredProcedure;

        var rows = new List<IpBanListEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var retryOrd = reader.GetOrdinal("RetryAfterSeconds");
            rows.Add(new IpBanListEntry(
                ClientIp: reader.GetString(reader.GetOrdinal("ClientIp")),
                FailedAttemptCount: reader.GetInt32(reader.GetOrdinal("FailedAttemptCount")),
                WindowStartedAt: DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("WindowStartedAt")), DateTimeKind.Utc),
                BannedUntil: reader.IsDBNull(reader.GetOrdinal("BannedUntil"))
                    ? null
                    : DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("BannedUntil")), DateTimeKind.Utc),
                LastReason: reader.IsDBNull(reader.GetOrdinal("LastReason"))
                    ? null
                    : reader.GetString(reader.GetOrdinal("LastReason")),
                UpdatedAt: DateTime.SpecifyKind(reader.GetDateTime(reader.GetOrdinal("UpdatedAt")), DateTimeKind.Utc),
                IsBanned: reader.GetBoolean(reader.GetOrdinal("IsBanned")),
                RetryAfterSeconds: reader.IsDBNull(retryOrd) ? null : reader.GetInt32(retryOrd)));
        }

        return rows;
    }

    private static void AddParam(DbCommand command, string name, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        command.Parameters.Add(p);
    }
}
