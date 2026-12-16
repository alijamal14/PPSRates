using System.Data.Common;
using LiveExchangeRates.Repositories.Interfaces;
using Microsoft.Data.SqlClient;

namespace LiveExchangeRates.Repositories.Implementations;
public sealed class SqlConnectionFactory : ISqlConnectionFactory
{
    private const string ConnectionStringName = "LiveRatesDb";
    private const string WriteConnectionStringName = "LiveRatesDbWrite";
    private const string PlaceholderServer = "YOUR_SQL_SERVER";
    private readonly string _connectionString;
    private readonly string? _writeConnectionString;

    public SqlConnectionFactory(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _connectionString = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured.");

        var writeCs = configuration.GetConnectionString(WriteConnectionStringName);
        _writeConnectionString = string.IsNullOrWhiteSpace(writeCs) ? null : writeCs;
    }

    public Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default) =>
        OpenAsync(_connectionString, ConnectionStringName, forceReadWrite: false, cancellationToken);

    public Task<DbConnection> CreateOpenWriteConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(_writeConnectionString))
        {
            return OpenAsync(_writeConnectionString, WriteConnectionStringName, forceReadWrite: false, cancellationToken);
        }

        return OpenAsync(_connectionString, ConnectionStringName, forceReadWrite: true, cancellationToken);
    }

    private static async Task<DbConnection> OpenAsync(
        string connectionString,
        string configName,
        bool forceReadWrite,
        CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) ||
            string.Equals(builder.DataSource.Trim(), PlaceholderServer, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Configure a valid SQL Server host in ConnectionStrings:{configName} (replace '{PlaceholderServer}').");
        }

        if (forceReadWrite)
        {
            builder.ApplicationIntent = ApplicationIntent.ReadWrite;
        }

        var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
