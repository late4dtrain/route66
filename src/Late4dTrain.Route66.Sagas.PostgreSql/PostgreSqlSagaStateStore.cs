using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Relational;
using Npgsql;
using NpgsqlTypes;

namespace Late4dTrain.Route66.Sagas.PostgreSql;

// Keeps saga records in one PostgreSQL table, one row per saga: the state, the unsent messages and the handled message IDs
// as jsonb in one row, so they are written together, with a version counter that every update and delete checks. jsonb normalises the JSON text it returns, which the saga engine doesn't mind.
// Uses NpgsqlConnection, which Npgsql pools by connection string, rather than NpgsqlDataSource: on .NET 8 and later the
// latter's base class isn't the one this .NET Standard build was compiled against, so it fails to load.
public class PostgreSqlSagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery, ISagaMaintenanceQuery, ISagaWorkQuery, ISagaPageQuery
{
    private const int SagaNameLength = 200;
    private const int SagaKeyLength = 250;

    private readonly PostgreSqlSagaStoreOptions _options;
    private readonly Func<NpgsqlConnection> _connectionFactory;
    private readonly string _table;

    public PostgreSqlSagaStateStore(PostgreSqlSagaStoreOptions options, Func<NpgsqlConnection>? connectionFactory = null)
    {
        _options = options.Snapshot(connectionFactory is not null);
        _connectionFactory = connectionFactory ?? (() => new NpgsqlConnection(_options.ConnectionString));
        _table = _options.QualifiedTableName;
    }

    // Creates the table and its index if they don't exist; run it as part of your database migrations. The partial index
    // keeps the resender's search for unsent messages cheap.
    public static string GetCreateTableScript(PostgreSqlSagaStoreOptions options)
    {
        options.ValidateNames("Sagas:Store");
        var table = options.QualifiedTableName;
        var index = $"\"{(options.TableName + "_unsent").Replace("\"", "\"\"")}\"";

        var dueIndex = $"\"{(options.TableName + "_due").Replace("\"", "\"\"")}\"";
        var workIndex = $"\"{(options.TableName + "_work").Replace("\"", "\"\"")}\"";
        return $@"CREATE SCHEMA IF NOT EXISTS {options.QualifiedSchemaName};
CREATE TABLE IF NOT EXISTS {table} (
    saga_name varchar({SagaNameLength}) NOT NULL,
    saga_key varchar({SagaKeyLength}) NOT NULL,
    state jsonb NULL,
    unsent_messages jsonb NULL,
    handled_message_ids jsonb NULL,
    maintenance_ticks bigint NULL,
    version bigint NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (saga_name, saga_key)
);
CREATE INDEX IF NOT EXISTS {index} ON {table} (updated_at) WHERE unsent_messages IS NOT NULL;
CREATE INDEX IF NOT EXISTS {workIndex} ON {table} (saga_name COLLATE ""C"", saga_key COLLATE ""C"")
    WHERE unsent_messages IS NOT NULL OR maintenance_ticks IS NOT NULL;
CREATE INDEX IF NOT EXISTS {dueIndex} ON {table} (saga_name, maintenance_ticks) WHERE maintenance_ticks IS NOT NULL;";
    }

    // Runs GetCreateTableScript: creates the schema, the table and its index if they don't exist. Needs permission to
    // create them.
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(GetCreateTableScript(_options), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Read-only deployment check for deterministic, case-sensitive key columns on PostgreSQL 12 and later.</summary>
    public async Task ValidateKeyComparisonAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // PostgreSQL stores a varchar limit as its character count plus the four-byte header.
        const string sql = @"SELECT count(*) = 2 FROM pg_catalog.pg_attribute a
JOIN pg_catalog.pg_collation c ON c.oid = a.attcollation
WHERE a.attrelid = to_regclass(@table) AND a.attname IN ('saga_name', 'saga_key')
  AND a.atttypid IN ('varchar'::regtype, 'text'::regtype) AND c.collisdeterministic
  AND (a.atttypmod = -1 OR a.atttypmod - 4 >= CASE a.attname WHEN 'saga_name' THEN @names ELSE @keys END)";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("table", NpgsqlDbType.Text) { Value = _table });
        command.Parameters.AddWithValue("names", SagaNameLength);
        command.Parameters.AddWithValue("keys", SagaKeyLength);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
        {
            throw new InvalidOperationException($"Exact saga keys require deterministic text columns with room for {SagaNameLength} characters in saga_name and {SagaKeyLength} in saga_key.");
        }
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"SELECT state::text, unsent_messages::text, handled_message_ids::text, version, maintenance_ticks FROM {_table} WHERE saga_name = @saga_name AND saga_key = @saga_key", sagaName, sagaKey);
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
        // varchar(n) silently truncates excess spaces. Never persist a different identity from the one supplied.
        EnsureFits(sagaName, SagaNameLength, "name");
        EnsureFits(sagaKey, SagaKeyLength, "key");
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"INSERT INTO {_table} (saga_name, saga_key, state, unsent_messages, handled_message_ids, maintenance_ticks, version, created_at, updated_at) VALUES (@saga_name, @saga_key, @state, @unsent_messages, @handled_message_ids, @maintenance_ticks, @version, now(), now())",
            sagaName,
            sagaKey);
        AddRecord(command, record);
        var initialVersion = SagaVersion.NewCounter();
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = initialVersion });

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return VersionText(initialVersion);
    }

    private static void EnsureFits(string value, int limit, string field)
    {
        if (value.Length <= limit)
        {
            return;
        }

        // A supplementary Unicode character occupies two UTF-16 code units but one PostgreSQL character.
        var characters = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (++characters > limit)
            {
                throw new InvalidOperationException($"A PostgreSQL saga {field} can contain at most {limit} characters.");
            }
            if (char.IsSurrogatePair(value, i))
            {
                i++;
            }
        }
    }

    public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
    {
        var expectedVersion = ParseVersion(sagaName, sagaKey, version);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(
            connection,
            $"UPDATE {_table} SET state = @state, unsent_messages = @unsent_messages, handled_message_ids = @handled_message_ids, maintenance_ticks = @maintenance_ticks, version = version + 1, updated_at = now() WHERE saga_name = @saga_name AND saga_key = @saga_key AND version = @version",
            sagaName,
            sagaKey);
        AddRecord(command, record);
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = expectedVersion });

        await ExpectOneRowAsync(command, sagaName, sagaKey, cancellationToken);

        return VersionText(expectedVersion + 1);
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = Command(connection, $"DELETE FROM {_table} WHERE saga_name = @saga_name AND saga_key = @saga_key AND version = @version", sagaName, sagaKey);
        command.Parameters.Add(new NpgsqlParameter("version", NpgsqlDbType.Bigint) { Value = ParseVersion(sagaName, sagaKey, version) });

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
        await using var connection = await OpenAsync(cancellationToken);
        // Only the first pending envelope can own the requested delivery.
        // Extract the field once instead of formatting and searching the entire jsonb batch.
        await using var command = new NpgsqlCommand($@"SELECT saga_key FROM {_table}
WHERE saga_name COLLATE ""C"" = @saga_name AND unsent_messages IS NOT NULL
  AND jsonb_typeof(unsent_messages -> 0 -> 'InputReceipt') = 'string'
  AND (unsent_messages -> 0 ->> 'InputReceipt') COLLATE ""C"" = @receipt_id", connection);
        command.Parameters.Add(new NpgsqlParameter("saga_name", NpgsqlDbType.Varchar) { Value = sagaName });
        command.Parameters.Add(new NpgsqlParameter("receipt_id", NpgsqlDbType.Text) { Value = receiptId });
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
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand($@"SELECT handled_message_ids,
    CASE WHEN unsent_messages IS NOT NULL THEN updated_at END
FROM {_table} WHERE saga_name COLLATE ""C"" = @name AND (unsent_messages IS NOT NULL OR maintenance_ticks IS NOT NULL)
LIMIT @count", connection);
        command.Parameters.AddWithValue("name", sagaName);
        command.Parameters.AddWithValue("count", limit);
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
        await using var connection = await OpenAsync(token);
        var predicate = kind switch
        {
            SagaPageKind.Pending when cutoff == DateTimeOffset.MaxValue => "unsent_messages IS NOT NULL",
            SagaPageKind.Pending => "unsent_messages IS NOT NULL AND updated_at < @cutoff",
            SagaPageKind.Maintenance => "maintenance_ticks <= @due",
            SagaPageKind.Timers => "(unsent_messages IS NOT NULL OR maintenance_ticks IS NOT NULL)",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var seek = afterKey is null ? string.Empty : @" AND saga_key COLLATE ""C"" > @after";
        await using var command = new NpgsqlCommand($@"SELECT saga_key, version FROM {_table}
WHERE saga_name COLLATE ""C"" = @name AND {predicate}{seek}
ORDER BY saga_key COLLATE ""C"" LIMIT @count", connection);
        command.Parameters.AddWithValue("name", sagaName);
        if (afterKey is not null)
            command.Parameters.AddWithValue("after", NpgsqlDbType.Text, afterKey);
        command.Parameters.AddWithValue("count", limit);
        if (kind == SagaPageKind.Maintenance)
            command.Parameters.AddWithValue("due", cutoff.UtcDateTime.Ticks);
        if (kind == SagaPageKind.Pending && cutoff != DateTimeOffset.MaxValue)
            command.Parameters.AddWithValue("cutoff", NpgsqlDbType.TimestampTz, cutoff.UtcDateTime);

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

        var filter = sagaNames is null ? string.Empty : " AND saga_name COLLATE \"C\" = ANY(@saga_names)";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT saga_name, saga_key FROM {_table} WHERE unsent_messages IS NOT NULL AND updated_at < @changed_before{filter} ORDER BY updated_at LIMIT @max_count",
            connection);
        if (sagaNames is not null)
        {
            command.Parameters.Add(new NpgsqlParameter("saga_names", NpgsqlDbType.Array | NpgsqlDbType.Varchar) { Value = sagaNames.ToArray() });
        }

        command.Parameters.Add(new NpgsqlParameter("changed_before", NpgsqlDbType.TimestampTz) { Value = changedBefore.UtcDateTime });
        command.Parameters.Add(new NpgsqlParameter("max_count", NpgsqlDbType.Integer) { Value = maxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var sagas = new List<SagaIdentity>();
        while (await reader.ReadAsync(cancellationToken))
        {
            sagas.Add(new SagaIdentity(reader.GetString(0), reader.GetString(1)));
        }

        return sagas;
    }

    private Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken) =>
        ConnectionFactory.OpenAsync<NpgsqlConnection>(_connectionFactory, cancellationToken);

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, string sagaName, string sagaKey)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter("saga_name", NpgsqlDbType.Varchar) { Value = sagaName });
        command.Parameters.Add(new NpgsqlParameter("saga_key", NpgsqlDbType.Varchar) { Value = sagaKey });

        return command;
    }

    private static void AddRecord(NpgsqlCommand command, SagaRecord record)
    {
        command.Parameters.Add(new NpgsqlParameter("state", NpgsqlDbType.Jsonb) { Value = (object?)record.State ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("unsent_messages", NpgsqlDbType.Jsonb) { Value = (object?)record.UnsentMessages ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("maintenance_ticks", NpgsqlDbType.Bigint) { Value = (object?)record.MaintenanceAt?.UtcDateTime.Ticks ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("handled_message_ids", NpgsqlDbType.Jsonb) { Value = (object?)record.HandledMessageIds ?? DBNull.Value });
    }

    private static string VersionText(long version)
    {
        return version.ToString(CultureInfo.InvariantCulture);
    }

    // No row changed: the saga was updated or deleted by another message since it was loaded.
    private static async Task ExpectOneRowAsync(NpgsqlCommand command, string sagaName, string sagaKey, CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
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
