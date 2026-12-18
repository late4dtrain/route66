using System.Data;
using System.Data.Common;

namespace Late4dTrain.Route66.Recovery.Relational;

// Compiled into each SQL provider. The store owns one connection per operation.
// A claim never holds a database lock while the application handler runs.
internal sealed class RecoveryTable
{
    private readonly Func<DbConnection> _create;
    private readonly string _table;
    private readonly string _setup;
    private readonly string _insert;
    private const string Fields = RecoveryPageSql.Fields;

    public RecoveryTable(Func<DbConnection> create, string tableName)
    {
        if (string.IsNullOrEmpty(tableName) || tableName.Length > 48 ||
            tableName.Any(c => !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')))
            throw new ArgumentException("Use a table name of 1–48 ASCII letters, digits or underscores.", nameof(tableName));
        _create = create;
        _table = RecoveryDialect.Table(tableName);
        _setup = RecoveryDialect.Setup(_table, tableName);
        _insert = RecoveryDialect.Insert(_table);
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _setup;
        await command.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    private static void Add(DbCommand command, string name, object value, DbType type = DbType.String)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        if (name == "@document") parameter.Size = RecoveryDialect.PayloadSize;
        command.Parameters.Add(parameter);
    }

    private static RecoveryRow Read(string owner, DbDataReader reader) =>
        new(owner, reader.GetString(0), reader.GetString(1), (RecoveryStatus)reader.GetInt32(2), reader.GetInt64(3),
            reader.GetString(5), reader.GetString(4));

    public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token) =>
        FindAsync(owner, key, null, null, token);

    public Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? quarantineRevision,
        CancellationToken token) =>
        FindAsync(owner, key, endpointId ?? throw new ArgumentNullException(nameof(endpointId)), quarantineRevision, token);

    private async Task<RecoveryRow?> FindAsync(string owner, string key, string? endpointId, string? quarantineRevision,
        CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Fields}, document FROM {_table} WHERE owner_id=@owner AND entry_key=@key";
        Add(command, "@owner", owner);
        Add(command, "@key", key);
        if (endpointId is not null)
        {
            command.CommandText += " AND " + RecoveryDialect.Endpoint;
            Add(command, "@endpoint", endpointId);
        }
        if (quarantineRevision is not null)
        {
            command.CommandText += $" AND status={(int)RecoveryStatus.Quarantined} AND revision=@revision";
            Add(command, "@revision", quarantineRevision);
        }
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(owner, reader) : null;
    }

    public async Task<bool> TryWriteAsync(RecoveryRow row, string? expected, long? leaseCutoff, CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        Add(command, "@owner", row.Owner);
        Add(command, "@endpoint", row.EndpointId);
        Add(command, "@key", row.Key);
        Add(command, "@revision", row.Revision);
        Add(command, "@status", (int)row.Status, DbType.Int32);
        Add(command, "@available", row.AvailableAt, DbType.Int64);
        Add(command, "@document", row.Document);
        if (expected is null)
        {
            if (leaseCutoff.HasValue) return false;
            command.CommandText = _insert;
        }
        else
        {
            command.CommandText = $@"UPDATE {_table} SET revision=@revision, status=@status, available_at=@available,
endpoint_id=@endpoint, document=@document
WHERE owner_id=@owner AND entry_key=@key AND revision=@expected
AND (({RecoveryDialect.Endpoint}) OR {RecoveryDialect.Unassigned})";
            Add(command, "@expected", expected);
            if (leaseCutoff.HasValue)
            {
                command.CommandText += $" AND status={(int)RecoveryStatus.Leased} AND available_at>@cutoff";
                Add(command, "@cutoff", leaseCutoff.Value, DbType.Int64);
            }
        }
        return await RecoveryDialect.AffectedAsync(command, token) == 1;
    }

    public async Task<IReadOnlyList<RecoveryWorkGroup>> ReadWorkAsync(string owner, long now, CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"SELECT status, CASE WHEN available_at <= @now THEN 1 ELSE 0 END,
       {RecoveryDialect.Count}(*), MIN(available_at)
FROM {_table} WHERE owner_id = @owner
GROUP BY status, CASE WHEN available_at <= @now THEN 1 ELSE 0 END";
        Add(command, "@owner", owner);
        Add(command, "@now", now, DbType.Int64);
        await using var reader = await command.ExecuteReaderAsync(token);
        var groups = new List<RecoveryWorkGroup>();
        while (await reader.ReadAsync(token))
            groups.Add(new RecoveryWorkGroup((RecoveryStatus)reader.GetInt32(0), reader.GetInt32(1) == 1,
                reader.GetInt64(2), reader.GetInt64(3)));
        return groups;
    }

    public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after,
        int limit, CancellationToken token) => ScanAsync(owner, null, scan, now, after, limit, token);

    public Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId, string? after,
        int limit, CancellationToken token)
    {
        if (endpointId is null) throw new ArgumentNullException(nameof(endpointId));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        return ScanAsync(owner, endpointId, RecoveryScan.All, 0, after, limit, token);
    }

    private async Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, string? endpointId, RecoveryScan scan,
        long now, string? after, int limit, CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        var filter = scan switch
        {
            RecoveryScan.All => "",
            RecoveryScan.Expired => $" AND status={(int)RecoveryStatus.Completed} AND available_at<=@now",
            _ => $" AND status IN ({(int)RecoveryStatus.Pending},{(int)RecoveryStatus.Leased}) AND available_at<=@now"
        };
        var sort = scan == RecoveryScan.All ? "entry_key" : "available_at, entry_key";
        command.CommandText = endpointId is not null
            ? RecoveryDialect.Quarantined(_table)
            : $"SELECT {RecoveryDialect.Top} {Fields} FROM {_table} WHERE owner_id=@owner AND entry_key>@after{filter} ORDER BY {sort} {RecoveryDialect.Limit}";
        Add(command, "@owner", owner);
        Add(command, "@after", after ?? "");
        if (endpointId is not null) Add(command, "@endpoint", endpointId);
        Add(command, "@count", limit, DbType.Int32);
        if (scan != RecoveryScan.All) Add(command, "@now", now, DbType.Int64);
        var rows = new List<RecoveryIndex>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            rows.Add(new RecoveryIndex(owner, reader.GetString(0), reader.GetString(1),
                (RecoveryStatus)reader.GetInt32(2), reader.GetInt64(3), reader.GetString(4)));
        }
        return rows;
    }

    public async Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token)
    {
        await using var connection = _create();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $@"DELETE FROM {_table} WHERE owner_id=@owner AND entry_key=@key AND revision=@revision
AND status={(int)RecoveryStatus.Completed} AND available_at<=@now";
        Add(command, "@owner", owner);
        Add(command, "@key", key);
        Add(command, "@revision", revision);
        Add(command, "@now", now, DbType.Int64);
        return await RecoveryDialect.AffectedAsync(command, token) == 1;
    }
}
