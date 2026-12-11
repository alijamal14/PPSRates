using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using LiveExchangeRates.Controllers;
using LiveExchangeRates.Models.Common;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Implementations;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class LiveRatesTests
{
    [Fact]
    public async Task SqlLiveRatesRepository_ExecutesStoredProcedureReadOnly_AndMapsRows()
    {
        var fakeCommand = new FakeDbCommand(
            columns: ["Currency", "Rate", "Note"],
            rows:
            [
                ["USD", 278.50m, DBNull.Value],
                ["EUR", 302.10m, "ECB"]
            ]);
        var factory = new FakeConnectionFactory(fakeCommand);
        var options = Options.Create(new LiveRatesDatabaseOptions
        {
            StoredProcedureName = "GetLiveRates",
            CommandTimeoutSeconds = 30
        });

        var repo = new SqlLiveRatesRepository(factory, options);
        var parameters = new Dictionary<string, string?> { ["BaseCurrency"] = "PKR" };

        var results = await repo.GetLiveRatesAsync(parameters);

        Assert.Equal("GetLiveRates", fakeCommand.CommandText);
        Assert.Equal(CommandType.StoredProcedure, fakeCommand.CommandType);
        Assert.Single(fakeCommand.Parameters);
        Assert.Equal("@BaseCurrency", ((DbParameter)fakeCommand.Parameters[0]!).ParameterName);
        Assert.Equal("PKR", ((DbParameter)fakeCommand.Parameters[0]!).Value);

        Assert.Equal(2, results.Count);
        Assert.Equal("USD", results[0]["Currency"]);
        Assert.Equal(278.50m, results[0]["Rate"]);
        Assert.Null(results[0]["Note"]);
        Assert.Equal("ECB", results[1]["Note"]);
    }

    [Fact]
    public async Task LiveRatesService_RejectsInvalidSqlParameterNames()
    {
        var repo = new StubLiveRatesRepository();
        var service = new LiveRatesService(repo, NullLogger<LiveRatesService>.Instance);

        var invalid = new Dictionary<string, string?> { ["Currency; DROP TABLE"] = "USD" };

        await Assert.ThrowsAsync<ArgumentException>(() => service.GetLiveRatesAsync(invalid));
    }

    [Fact]
    public async Task LiveRatesService_NormalizesParameterNames_AndDelegatesToRepository()
    {
        var repo = new StubLiveRatesRepository();
        var service = new LiveRatesService(repo, NullLogger<LiveRatesService>.Instance);

        var result = await service.GetLiveRatesAsync(new Dictionary<string, string?> { ["@Base"] = "USD" });

        Assert.Single(result);
        Assert.NotNull(repo.LastParameters);
        Assert.True(repo.LastParameters.ContainsKey("Base"));
        Assert.Equal("USD", repo.LastParameters["Base"]);
    }

    [Fact]
    public async Task LiveRatesController_ReturnsOkWithEnvelope_AndForwardsQueryParameters()
    {
        var stubService = new StubLiveRatesService();
        var controller = new LiveRatesController(stubService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Request.QueryString = new QueryString("?Currency=USD");

        var actionResult = await controller.GetLiveRates(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var envelope = Assert.IsType<ApiResponse<IReadOnlyList<IReadOnlyDictionary<string, object?>>>>(ok.Value);
        Assert.True(envelope.Success);
        Assert.NotNull(envelope.Data);
        Assert.Single(envelope.Data);
        Assert.Equal("USD", stubService.LastParameters!["Currency"]);
    }

    [Fact]
    public async Task SqlConnectionFactory_ThrowsClearError_WhenPlaceholderServerNotConfigured()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:LiveRatesDb"] =
                    "Server=YOUR_SQL_SERVER;Database=DBRatesLiveApi;User Id=DBRatesLiveApi_User;Password=secret;"
            })
            .Build();

        var factory = new SqlConnectionFactory(config);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.CreateOpenConnectionAsync());
        Assert.Contains("YOUR_SQL_SERVER", ex.Message);
    }

    private sealed class StubLiveRatesRepository : ILiveRatesRepository
    {
        public IReadOnlyDictionary<string, string?>? LastParameters { get; private set; }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
            IReadOnlyDictionary<string, string?>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            LastParameters = parameters;
            IReadOnlyList<IReadOnlyDictionary<string, object?>> data =
            [
                new Dictionary<string, object?> { ["Currency"] = "USD", ["Rate"] = 1.0m }
            ];
            return Task.FromResult(data);
        }
    }

    private sealed class StubLiveRatesService : ILiveRatesService
    {
        public IReadOnlyDictionary<string, string?>? LastParameters { get; private set; }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
            IReadOnlyDictionary<string, string?>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            LastParameters = parameters;
            IReadOnlyList<IReadOnlyDictionary<string, object?>> data =
            [
                new Dictionary<string, object?> { ["Currency"] = "USD", ["Rate"] = 278.5m }
            ];
            return Task.FromResult(data);
        }
    }

    private sealed class FakeConnectionFactory(FakeDbCommand command) : ISqlConnectionFactory
    {
        public Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DbConnection>(new FakeDbConnection(command));
    }

    private sealed class FakeDbConnection(FakeDbCommand command) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "DBRatesLiveApi";
        public override string DataSource => "FakeSqlServer";
        public override string ServerVersion => "16.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => command;
    }

    private sealed class FakeDbCommand(string[] columns, object?[][] rows) : DbCommand
    {
        private readonly FakeDbParameterCollection _parameters = new();

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => throw new NotSupportedException("Read-only only");
        public override object? ExecuteScalar() => throw new NotSupportedException("Read-only only");
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeDbParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            new FakeDbDataReader(columns, rows);
    }

    private sealed class FakeDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];
        public override int Count => _items.Count;
        public override object SyncRoot => ((ICollection)_items).SyncRoot;
        public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
        public override int IndexOf(string parameterName) =>
            _items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.OrdinalIgnoreCase));
        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) { var i = IndexOf(parameterName); if (i >= 0) RemoveAt(i); }
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }

    private sealed class FakeDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override object? Value { get; set; }
        public override bool SourceColumnNullMapping { get; set; }
        public override int Size { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class FakeDbDataReader(string[] columns, object?[][] rows) : DbDataReader
    {
        private int _index = -1;
        public override int FieldCount => columns.Length;
        public override bool HasRows => rows.Length > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool Read() => ++_index < rows.Length;
        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());
        public override string GetName(int ordinal) => columns[ordinal];
        public override int GetOrdinal(string name) =>
            Array.FindIndex(columns, c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        public override object GetValue(int ordinal) => rows[_index][ordinal] ?? DBNull.Value;
        public override bool IsDBNull(int ordinal) => rows[_index][ordinal] is null or DBNull;
        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
            Task.FromResult(IsDBNull(ordinal));

        public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
        public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => (char)GetValue(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
        public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
        public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
        public override double GetDouble(int ordinal) => (double)GetValue(ordinal);
        public override IEnumerator GetEnumerator() => rows.GetEnumerator();
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => (float)GetValue(ordinal);
        public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
        public override short GetInt16(int ordinal) => (short)GetValue(ordinal);
        public override int GetInt32(int ordinal) => (int)GetValue(ordinal);
        public override long GetInt64(int ordinal) => (long)GetValue(ordinal);
        public override string GetString(int ordinal) => (string)GetValue(ordinal);
        public override int GetValues(object[] values) => 0;
        public override bool NextResult() => false;
    }
}
