using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Relational;
using Microsoft.Data.SqlClient;

namespace Late4dTrain.Route66.Sagas.SqlServer;

// Keeps saga records in one SQL Server table, one row per saga: the state, the unsent messages and the handled message IDs
// in one row, so they are written together, with a version counter that every update and delete checks.
public class SqlServerSagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery
{
    // Violations of a primary key or unique index: the saga was inserted by another message first.
    private const int PrimaryKeyViolation = 2627;
    private const int UniqueIndexViolation = 2601;

    private const int SagaNameLength = 200;
    private const int SagaKeyLength = 250;

    private readonly SqlServerSagaStoreOptions _options;
    private readonly Func<SqlConnection> _connectionFactory;
    private readonly string _table;
    private readonly string _namePredicate;
    private readonly string _identityPredicate;
    private volatile bool _validated;

    public SqlServerSagaStateStore(SqlServerSagaStoreOptions options, Func<SqlConnection>? connectionFactory = null)
    {
        _options = options.Snapshot(connectionFactory is not null);
        _connectionFactory = connectionFactory ?? (() => new SqlConnection(_options.ConnectionString));
        _table = _options.QualifiedTableName;
        _namePredicate = _options.UseExactKeys
            ? "[SagaNameBytes] = CONVERT(VARBINARY(400), @SagaName)"
            : "[SagaName] = @SagaName";
        _identityPredicate = _namePredicate + (_options.UseExactKeys
            ? " AND [SagaKeyBytes] = CONVERT(VARBINARY(500), @SagaKey)"
            : " AND [SagaKey] = @SagaKey");
    }

    // Creates the table and its index if they don't exist; run it as part of your database migrations. The primary key fits
    // SQL Server's 900-byte limit: saga names up to 200 characters and keys up to 250. The filtered index keeps the
    // resender's search for unsent messages cheap.
    public static string GetCreateTableScript(SqlServerSagaStoreOptions options)
    {
        options.ValidateNames("Sagas:Store");
        var table = options.QualifiedTableName;
        var tableName = options.TableName.Replace("]", "]]");
        var identity = options.UseExactKeys ? @"[SagaNameBytes] VARBINARY(400) NOT NULL,
    [SagaKeyBytes] VARBINARY(500) NOT NULL,
    [SagaName] AS CONVERT(NVARCHAR(200), [SagaNameBytes]),
    [SagaKey] AS CONVERT(NVARCHAR(250), [SagaKeyBytes])" : $@"[SagaName] NVARCHAR({SagaNameLength}) NOT NULL,
    [SagaKey] NVARCHAR({SagaKeyLength}) NOT NULL";
        var primaryKey = options.UseExactKeys ? "[SagaNameBytes], [SagaKeyBytes]" : "[SagaName], [SagaKey]";

        return $@"IF SCHEMA_ID(N'{options.Schema.Replace("'", "''")}') IS NULL
EXEC(N'CREATE SCHEMA {options.QualifiedSchemaName.Replace("'", "''")}');
IF OBJECT_ID(N'{table.Replace("'", "''")}', N'U') IS NULL
CREATE TABLE {table} (
    {identity},
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_{tableName}] PRIMARY KEY ({primaryKey})
);
{SchemaCheck(options)}
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_{options.TableName.Replace("'", "''")}_Unsent' AND [object_id] = OBJECT_ID(N'{table.Replace("'", "''")}'))
CREATE INDEX [IX_{tableName}_Unsent] ON {table} ([UpdatedAt]) WHERE [UnsentMessages] IS NOT NULL;";
    }

    // Keep the legacy layout and exact layout separate even if the deployment points at the wrong table.
    internal static string SchemaCheck(SqlServerSagaStoreOptions options)
    {
        var table = options.QualifiedTableName.Replace("'", "''");
        if (!options.UseExactKeys)
        {
            return $@"IF OBJECT_ID(N'{table}', N'U') IS NULL
    OR COL_LENGTH(N'{table}', N'SagaName') IS NULL OR COL_LENGTH(N'{table}', N'SagaKey') IS NULL
    OR COL_LENGTH(N'{table}', N'SagaNameBytes') IS NOT NULL OR COL_LENGTH(N'{table}', N'SagaKeyBytes') IS NOT NULL
    THROW 51066, 'Expected the legacy Route66 saga table. Check TableName and UseExactKeys.', 1;";
        }

        return $@"IF NOT EXISTS (
    SELECT 1 FROM sys.indexes AS i
    WHERE i.[object_id] = OBJECT_ID(N'{table}', N'U') AND i.is_primary_key = 1 AND i.is_disabled = 0
      AND i.ignore_dup_key = 0
      AND INDEX_COL(N'{table}', i.index_id, 1) = N'SagaNameBytes'
      AND INDEX_COL(N'{table}', i.index_id, 2) = N'SagaKeyBytes'
      AND INDEX_COL(N'{table}', i.index_id, 3) IS NULL
      AND COLUMNPROPERTY(i.[object_id], N'SagaName', 'IsComputed') = 1
      AND COLUMNPROPERTY(i.[object_id], N'SagaKey', 'IsComputed') = 1
      AND (SELECT COUNT(*) FROM sys.columns AS c WHERE c.[object_id] = i.[object_id]
           AND c.system_type_id = TYPE_ID(N'varbinary') AND c.is_ansi_padded = 1 AND c.is_computed = 0 AND
             ((c.name = N'SagaNameBytes' AND c.max_length = 400) OR (c.name = N'SagaKeyBytes' AND c.max_length = 500))) = 2)
    THROW 51066, 'Expected the exact Route66 saga table. Provision or migrate before enabling UseExactKeys.', 1;";
    }

    /// <summary>Check the selected identity layout without provisioning or changing data.</summary>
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
        await using var command = Command(connection, $"SELECT [State], [UnsentMessages], [HandledMessageIds], [Version] FROM {_table} WHERE {_identityPredicate}", sagaName, sagaKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        return await reader.ReadAsync(cancellationToken)
            ? new StoredSagaState(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                VersionText(reader.GetInt64(3)))
            : null;
    }

    public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
    {
        EnsureFitsTheColumns(sagaName, sagaKey);
        await using var connection = await OpenAsync(cancellationToken);
        var columns = _options.UseExactKeys ? "[SagaNameBytes], [SagaKeyBytes]" : "[SagaName], [SagaKey]";
        var values = _options.UseExactKeys ? "CONVERT(VARBINARY(400), @SagaName), CONVERT(VARBINARY(500), @SagaKey)" : "@SagaName, @SagaKey";
        await using var command = Command(
            connection,
            $"INSERT INTO {_table} ({columns}, [State], [UnsentMessages], [HandledMessageIds], [Version], [CreatedAt], [UpdatedAt]) VALUES ({values}, @State, @UnsentMessages, @HandledMessageIds, @Version, SYSUTCDATETIME(), SYSUTCDATETIME())",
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
            $"UPDATE {_table} SET [State] = @State, [UnsentMessages] = @UnsentMessages, [HandledMessageIds] = @HandledMessageIds, [Version] = [Version] + 1, [UpdatedAt] = SYSUTCDATETIME() WHERE {_identityPredicate} AND [Version] = @Version",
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
            $"DELETE FROM {_table} WHERE {_identityPredicate} AND [Version] = @Version",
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
        // Keep the indexed name predicate and verify the exact bytes, including trailing spaces.
        // A JSON escape within the leading digest can hide a match from the literal search.
        var exactName = _options.UseExactKeys ? _namePredicate :
            "[SagaName] = @SagaName AND CONVERT(VARBINARY(MAX), [SagaName]) = CONVERT(VARBINARY(MAX), @SagaName)";
        command.CommandText = $@"SELECT {KeyProjection} FROM {_table}
WHERE {exactName}
  AND [UnsentMessages] IS NOT NULL
  AND (LEFT([UnsentMessages], LEN(@Prefix)) COLLATE Latin1_General_100_BIN2 <> @Prefix
       OR CHARINDEX(N'\', SUBSTRING([UnsentMessages], LEN(@Prefix) + 1, 64) COLLATE Latin1_General_100_BIN2) > 0
       OR CHARINDEX(@ReceiptId, [UnsentMessages] COLLATE Latin1_General_100_BIN2) > 0)";
        command.Parameters.Add("@SagaName", SqlDbType.NVarChar, SagaNameLength).Value = sagaName;
        command.Parameters.Add("@Prefix", SqlDbType.NVarChar, PendingDeliveryFilter.Prefix.Length).Value = PendingDeliveryFilter.Prefix;
        command.Parameters.Add("@ReceiptId", SqlDbType.NVarChar, 64).Value = receiptId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<string>();
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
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

                var column = _options.UseExactKeys ? "[SagaNameBytes]" : "CONVERT(VARBINARY(MAX), [SagaName])";
                filter = $" AND {column} IN ({string.Join(", ", parameters)})";
            }
        }

        var nameProjection = _options.UseExactKeys ? "CONVERT(NVARCHAR(200), [SagaNameBytes])" : "[SagaName]";
        command.CommandText = $"SELECT {top} {nameProjection}, {KeyProjection} FROM {_table} WHERE [UnsentMessages] IS NOT NULL AND [UpdatedAt] < @ChangedBefore{filter} ORDER BY [UpdatedAt]";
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

    // The readable computed columns are for operators. Recover work by the same bytes used for CRUD.
    private string KeyProjection => _options.UseExactKeys ? "CONVERT(NVARCHAR(250), [SagaKeyBytes])" : "[SagaKey]";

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
