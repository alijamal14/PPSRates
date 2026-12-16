using System.Data.Common;

namespace LiveExchangeRates.Repositories.Interfaces;

/// <summary>
/// Factory interface for creating and opening database connections.
/// </summary>
public interface ISqlConnectionFactory
{
    Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default);

    Task<DbConnection> CreateOpenWriteConnectionAsync(CancellationToken cancellationToken = default) =>
        CreateOpenConnectionAsync(cancellationToken);
}
