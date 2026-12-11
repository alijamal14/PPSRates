using System.Data.Common;
using LiveExchangeRates.Repositories.Interfaces;
using Microsoft.Data.SqlClient;

namespace LiveExchangeRates.Repositories.Implementations;
public sealed class SqlConnectionFactory : ISqlConnectionFactory
{
    private const string ConnectionStringName = "LiveRatesDb";
    private const string PlaceholderServer = "YOUR_SQL_SERVER";
    private readonly string _connectionString;

    public SqlConnectionFactory(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        _connectionString = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured.");
    }

    public async Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var builder = new SqlConnectionStringBuilder(_connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) ||
            string.Equals(builder.DataSource.Trim(), PlaceholderServer, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Configure a valid SQL Server host in ConnectionStrings:{ConnectionStringName} (replace '{PlaceholderServer}').");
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
