using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Relational;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Sagas.SqlServer;

// Keeps saga records in one SQL Server table, one row per saga: the state, the unsent messages and the handled message IDs
// in one row, so they are written together, with a version counter that every update and delete checks.
public class SqlServerSagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery, ISagaMaintenanceQuery, ISagaWorkQuery, ISagaPageQuery
{
    // Violations of a primary key or unique index: the saga was inserted by another message first.
    private const int PrimaryKeyViolation = 2627;
    private const int UniqueIndexViolation = 2601;

    private const int SagaNameLength = 200;
    private const int SagaKeyLength = 250;
    private const string NameBytes = "CONVERT(VARBINARY(400), @SagaName)";
    private const string KeyBytes = "CONVERT(VARBINARY(500), @SagaKey)";
    private const string NamePredicate = "[SagaNameBytes] = " + NameBytes;
    private const string IdentityPredicate = NamePredicate + " AND [SagaKeyBytes] = " + KeyBytes;

    // The readable computed columns are for operators. Recover work from the same bytes used for CRUD.
    private const string NameProjection = "CONVERT(NVARCHAR(200), [SagaNameBytes])";
    private const string KeyProjection = "CONVERT(NVARCHAR(250), [SagaKeyBytes])";

    private readonly SqlServerSagaStoreOptions _options;
    private readonly Func<SqlConnection> _connectionFactory;
    private readonly string _table;
    private volatile bool _validated;

    public SqlServerSagaStateStore(SqlServerSagaStoreOptions options, Func<SqlConnection>? connectionFactory = null)
    {
        _options = options.Snapshot(connectionFactory is not null);
        _connectionFactory = connectionFactory ?? (() => new SqlConnection(_options.ConnectionString));
        _table = _options.QualifiedTableName;
    }

    // The two bounded binary columns fit SQL Server's 900-byte primary key limit and preserve
    // UTF-16 identity independently of database collation and trailing spaces.
    public static string GetCreateTableScript(SqlServerSagaStoreOptions options)
    {
        options.ValidateNames("Sagas:Store");
        var table = options.QualifiedTableName;
        var tableName = options.TableName.Replace("]", "]]");

        return $@"IF SCHEMA_ID(N'{options.Schema.Replace("'", "''")}') IS NULL
EXEC(N'CREATE SCHEMA {options.QualifiedSchemaName.Replace("'", "''")}');
IF OBJECT_ID(N'{table.Replace("'", "''")}', N'U') IS NULL
CREATE TABLE {table} (
    [SagaNameBytes] VARBINARY(400) NOT NULL,
    [SagaKeyBytes] VARBINARY(500) NOT NULL,
    [SagaName] AS {NameProjection},
    [SagaKey] AS {KeyProjection},
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [MaintenanceTicks] BIGINT NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_{tableName}] PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes])
);
{SchemaCheck(options)}
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_{options.TableName.Replace("'", "''")}_Unsent' AND [object_id] = OBJECT_ID(N'{table.Replace("'", "''")}'))
CREATE INDEX [IX_{tableName}_Unsent] ON {table} ([UpdatedAt]) WHERE [UnsentMessages] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_{options.TableName.Replace("'", "''")}_Due' AND [object_id] = OBJECT_ID(N'{table.Replace("'", "''")}'))
CREATE INDEX [IX_{tableName}_Due] ON {table} ([SagaNameBytes], [MaintenanceTicks]) WHERE [MaintenanceTicks] IS NOT NULL;";
    }

    private static string SchemaCheck(SqlServerSagaStoreOptions options)
    {
        var table = options.QualifiedTableName.Replace("'", "''");
        return $@"IF NOT EXISTS (
    SELECT 1 FROM sys.indexes AS i
    WHERE i.[object_id] = OBJECT_ID(N'{table}', N'U') AND i.is_primary_key = 1 AND i.is_disabled = 0
      AND i.ignore_dup_key = 0 AND COL_LENGTH(N'{table}', N'MaintenanceTicks') = 8
      AND INDEX_COL(N'{table}', i.index_id, 1) = N'SagaNameBytes'
      AND INDEX_COL(N'{table}', i.index_id, 2) = N'SagaKeyBytes'
      AND INDEX_COL(N'{table}', i.index_id, 3) IS NULL
      AND COLUMNPROPERTY(i.[object_id], N'SagaName', 'IsComputed') = 1
      AND COLUMNPROPERTY(i.[object_id], N'SagaKey', 'IsComputed') = 1
      AND (SELECT COUNT(*) FROM sys.columns AS c WHERE c.[object_id] = i.[object_id]
           AND c.system_type_id = TYPE_ID(N'varbinary') AND c.is_ansi_padded = 1 AND c.is_computed = 0 AND
             ((c.name = N'SagaNameBytes' AND c.max_length = 400) OR (c.name = N'SagaKeyBytes' AND c.max_length = 500))) = 2)
    THROW 51066, 'Expected the Route66 saga table with a binary primary key. Check the schema and table name.', 1;";
    }

    /// <summary>Check the binary saga identity columns and primary key without changing data.</summary>
    public async Task ValidateSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await ConnectionFactory.OpenAsync<SqlConnection>(_connectionFactory, cancellationToken);
        await ValidateAsync(connection, cancellationToken);
    }

    private async Task ValidateAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(SchemaCheck(_options), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        _validated = true;
    }

    // Runs GetCreateTableScript: creates the schema, the table and its index if they don't exist. Needs permission to
    // create them.
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await ConnectionFactory.OpenAsync<SqlConnection>(_connectionFactory, cancellationToken);
        await using var command = new SqlCommand(GetCreateTableScript(_options), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        _validated = true;
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        EnsureFitsTheColumns(sagaName, sagaKey);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"SELECT [State], [UnsentMessages], [HandledMessageIds], [Version], [MaintenanceTicks] FROM {_table} WHERE {IdentityPredicate}", sagaName, sagaKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        return await reader.ReadAsync(cancellationToken)
            ? new StoredSagaState(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                VersionText(reader.GetInt64(3)), reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero))
            : null;
    }

    public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
    {
        EnsureFitsTheColumns(sagaName, sagaKey);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $@"INSERT INTO {_table} ([SagaNameBytes], [SagaKeyBytes], [State], [UnsentMessages], [HandledMessageIds], [MaintenanceTicks], [Version], [CreatedAt], [UpdatedAt])
VALUES ({NameBytes}, {KeyBytes}, @State, @UnsentMessages, @HandledMessageIds, @MaintenanceTicks, @Version, SYSUTCDATETIME(), SYSUTCDATETIME())",
            sagaName,
            sagaKey);
        AddRecord(command, record);
        var initialVersion = SagaVersion.NewCounter();
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = initialVersion;

        try
        {
            // An index with IGNORE_DUP_KEY can skip the insert with only a warning. Never report a
            // new version until this attempt actually inserted the record.
            await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is PrimaryKeyViolation or UniqueIndexViolation)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return VersionText(initialVersion);
    }

    public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
    {
        EnsureFitsTheColumns(sagaName, sagaKey);
        var expectedVersion = ParseVersion(sagaName, sagaKey, version);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"UPDATE {_table} SET [State] = @State, [UnsentMessages] = @UnsentMessages, [HandledMessageIds] = @HandledMessageIds, [MaintenanceTicks] = @MaintenanceTicks, [Version] = [Version] + 1, [UpdatedAt] = SYSUTCDATETIME() WHERE {IdentityPredicate} AND [Version] = @Version",
            sagaName,
            sagaKey);
        AddRecord(command, record);
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = expectedVersion;

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);

        return VersionText(expectedVersion + 1);
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        EnsureFitsTheColumns(sagaName, sagaKey);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"DELETE FROM {_table} WHERE {IdentityPredicate} AND [Version] = @Version",
            sagaName,
            sagaKey);
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = ParseVersion(sagaName, sagaKey, version);

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);
    }

    public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default)
    {
        return FindPendingAsync(null, changedBefore, maxCount, cancellationToken);
    }

    Task<IReadOnlyList<SagaIdentity>> ISagaOutboxQuery.FindWithUnsentMessagesAsync(
        IReadOnlyCollection<string> sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        return FindPendingAsync(sagaNames ?? throw new ArgumentNullException(nameof(sagaNames)), changedBefore, maxCount, cancellationToken);
    }

    async Task<IReadOnlyList<string>> ISagaPendingDeliveryQuery.FindPendingKeysAsync(
        string sagaName, string receiptId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureFitsTheColumns(sagaName, string.Empty);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Decode only the first envelope's properties. Matching the string bytes keeps the
        // receipt exact across collations, JSON escaping and property order.
        command.CommandText = $@"SELECT {KeyProjection} FROM {_table}
WHERE {NamePredicate}
  AND [UnsentMessages] IS NOT NULL
  AND EXISTS (
      SELECT 1 FROM OPENJSON(CASE WHEN ISJSON([UnsentMessages]) = 1 THEN [UnsentMessages] END, '$[0]')
      WHERE CONVERT(VARBINARY(MAX), [key]) = CONVERT(VARBINARY(MAX), N'InputReceipt') AND [type] = 1
        AND CONVERT(VARBINARY(MAX), [value]) = @ReceiptId
  )";
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        command.Parameters.Add("@ReceiptId", SqlDbType.VarBinary, -1).Value = Encoding.Unicode.GetBytes(receiptId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    async Task<IReadOnlyList<SagaWorkRow>> ISagaWorkQuery.ReadWorkAsync(string sagaName, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (limit < 1) return Array.Empty<SagaWorkRow>();
        EnsureFitsTheColumns(sagaName, string.Empty);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"SELECT TOP (@Count) [HandledMessageIds],
    CASE WHEN [UnsentMessages] IS NOT NULL THEN [UpdatedAt] END
FROM {_table} WHERE {NamePredicate} AND ([UnsentMessages] IS NOT NULL OR [MaintenanceTicks] IS NOT NULL)";
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        command.Parameters.Add("@Count", SqlDbType.Int).Value = limit;
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<SagaWorkRow>();
        while (await reader.ReadAsync(token))
            rows.Add(new SagaWorkRow(reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero)));
        return rows;
    }

    async Task<IReadOnlyList<string>> ISagaMaintenanceQuery.FindMaintenanceKeysAsync(
        string sagaName, DateTimeOffset? dueBy, string? afterKey, int maxCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxCount <= 0) return Array.Empty<string>();
        var kind = dueBy is null ? SagaPageKind.Pending : SagaPageKind.Maintenance;
        var page = await ((ISagaPageQuery)this).ReadPageAsync(sagaName, kind, dueBy ?? DateTimeOffset.MaxValue,
            afterKey, null, maxCount, cancellationToken);
        return page.Items.Select(item => item.Key).ToList();
    }

    async Task<SagaKeyPage> ISagaPageQuery.ReadPageAsync(string sagaName, SagaPageKind kind, DateTimeOffset cutoff,
        string? afterKey, string? continuation, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        EnsureFitsTheColumns(sagaName, afterKey ?? string.Empty);
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        var predicate = kind switch
        {
            SagaPageKind.Pending when cutoff == DateTimeOffset.MaxValue => "[UnsentMessages] IS NOT NULL",
            SagaPageKind.Pending => "[UnsentMessages] IS NOT NULL AND [UpdatedAt] < @Cutoff",
            SagaPageKind.Maintenance => "[MaintenanceTicks] <= @Due",
            SagaPageKind.Timers => "([UnsentMessages] IS NOT NULL OR [MaintenanceTicks] IS NOT NULL)",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        // Odd byte counts cannot round-trip through the UTF-16 point lookup or exclusive seek.
        var seek = afterKey is null ? string.Empty : " AND [SagaKeyBytes] > CONVERT(VARBINARY(500), @After)";
        command.CommandText = $@"SELECT TOP (@Count) {KeyProjection}, [Version] FROM {_table}
WHERE {NamePredicate} AND {predicate}{seek}
  AND DATALENGTH([SagaKeyBytes]) % 2 = 0
ORDER BY [SagaKeyBytes]";
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        if (afterKey is not null)
            command.Parameters.Add("@After", SqlDbType.NVarChar, SagaKeyLength).Value = afterKey;
        command.Parameters.Add("@Count", SqlDbType.Int).Value = limit;
        if (kind == SagaPageKind.Maintenance)
            command.Parameters.Add("@Due", SqlDbType.BigInt).Value = cutoff.UtcDateTime.Ticks;
        if (kind == SagaPageKind.Pending && cutoff != DateTimeOffset.MaxValue)
            command.Parameters.Add("@Cutoff", SqlDbType.DateTime2).Value = cutoff.UtcDateTime;

        await using var reader = await command.ExecuteReaderAsync(token);
        var items = new List<SagaCandidate>();
        while (await reader.ReadAsync(token))
            items.Add(new SagaCandidate(reader.GetString(0), VersionText(reader.GetInt64(1))));
        return new SagaKeyPage(items, items.Count == limit);
    }

    private async Task<IReadOnlyList<SagaIdentity>> FindPendingAsync(
        IReadOnlyCollection<string>? sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (sagaNames is not null && (sagaNames.Count == 0 || maxCount <= 0))
        {
            return Array.Empty<SagaIdentity>();
        }

        // Stay below SQL Server's 2,100 parameter limit. For larger registrations, stream in the
        // same order and count matches on the client so foreign rows never consume the limit.
        var streamedNames = sagaNames is { Count: > 2000 } ? new HashSet<string>(sagaNames, StringComparer.Ordinal) : null;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        var top = streamedNames is null ? "TOP (@MaxCount)" : string.Empty;
        var filter = string.Empty;
        if (streamedNames is null)
        {
            command.Parameters.Add("@MaxCount", SqlDbType.Int).Value = maxCount;
            if (sagaNames is not null)
            {
                // Compare the exact UTF-16 bytes even on databases with a case-insensitive collation.
                var parameters = new List<string>();
                foreach (var name in sagaNames)
                {
                    var parameter = "@Name" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                    command.Parameters.Add(parameter, SqlDbType.VarBinary, -1).Value = Encoding.Unicode.GetBytes(name);
                    parameters.Add(parameter);
                }

                filter = $" AND [SagaNameBytes] IN ({string.Join(", ", parameters)})";
            }
        }

        command.CommandText = $"SELECT {top} {NameProjection}, {KeyProjection} FROM {_table} WHERE [UnsentMessages] IS NOT NULL AND [UpdatedAt] < @ChangedBefore{filter} ORDER BY [UpdatedAt]";
        command.Parameters.Add("@ChangedBefore", SqlDbType.DateTime2).Value = changedBefore.UtcDateTime;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var sagas = new List<SagaIdentity>();
        while (sagas.Count < maxCount && await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (streamedNames is null || streamedNames.Contains(name))
            {
                sagas.Add(new SagaIdentity(name, reader.GetString(1)));
            }
        }

        return sagas;
    }

    // SqlClient would silently cut a longer name or key to the column's size, so two sagas whose keys share their first
    // 250 characters would be one row. The message gives lengths only: a key can be a business identifier.
    private static void EnsureFitsTheColumns(string sagaName, string sagaKey)
    {
        if (sagaName.Length > SagaNameLength)
        {
            throw new InvalidOperationException($"The {sagaName} saga can't be stored in SQL Server: its name is {sagaName.Length} characters, but the SagaName column holds at most {SagaNameLength}.");
        }

        if (sagaKey.Length > SagaKeyLength)
        {
            throw new InvalidOperationException($"The {sagaName} saga can't be stored in SQL Server: its key is {sagaKey.Length} characters, but the SagaKey column holds at most {SagaKeyLength}.");
        }
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = await ConnectionFactory.OpenAsync<SqlConnection>(_connectionFactory, cancellationToken);
        try
        {
            if (!_validated)
            {
                await ValidateAsync(connection, cancellationToken);
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static SqlCommand Command(SqlConnection connection, string sql, string sagaName, string sagaKey)
    {
        var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        command.Parameters.Add("@SagaKey", SqlDbType.NVarChar, SagaKeyLength).Value = sagaKey;

        return command;
    }

    private static void AddRecord(SqlCommand command, SagaRecord record)
    {
        command.Parameters.Add("@State", SqlDbType.NVarChar, -1).Value = (object?)record.State ?? DBNull.Value;
        command.Parameters.Add("@UnsentMessages", SqlDbType.NVarChar, -1).Value = (object?)record.UnsentMessages ?? DBNull.Value;
        command.Parameters.Add("@MaintenanceTicks", SqlDbType.BigInt).Value = (object?)record.MaintenanceAt?.UtcDateTime.Ticks ?? DBNull.Value;
        command.Parameters.Add("@HandledMessageIds", SqlDbType.NVarChar, -1).Value = (object?)record.HandledMessageIds ?? DBNull.Value;
    }

    private static string VersionText(long version)
    {
        return version.ToString(CultureInfo.InvariantCulture);
    }

    // No row changed: the saga was updated or deleted by another message since it was loaded.
    private static async Task ExpectOneRowAsync(SqlCommand command, string sagaName, string sagaKey, CancellationToken cancellationToken)
    {
        // SqlClient may report -1 under SET NOCOUNT ON. Read the actual write count in the same batch.
        command.CommandText += "; SELECT @@ROWCOUNT;";
        if (await command.ExecuteScalarAsync(cancellationToken) is not 1)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    // A version this store didn't hand out can't match any row.
    private static long ParseVersion(string sagaName, string sagaKey, string version)
    {
        return long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new SagaConflictException(sagaName, sagaKey);
    }
}
