using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Outbox;

namespace Late4dTrain.Route66.Relational;

// A quarantined row retains its payload but has no availability, so it cannot enter
// either the scheduled or the targeted receipt claim paths. Only resume sets it again.
internal sealed class OutboxRecoveryQueries
{
    private readonly ReceiptDatabase _database;
    private readonly string _fail;
    private readonly string _list;
    private readonly string _find;
    private readonly string _resume;

    public OutboxRecoveryQueries(ReceiptDatabase database, string table, string list)
    {
        _database = database;
        _list = list;
        _fail = $@"UPDATE {table} SET recovery_data = @data, quarantine_revision = @revision,
    lease_id = NULL, available_at_ms = CASE WHEN @revision IS NULL THEN {ReceiptDialect.Now} + @duration END
WHERE owner_id = @owner AND receipt_id = @id AND lease_id = @lease AND next_index = @cursor
    AND available_at_ms > {ReceiptDialect.Now};";
        _find = $@"SELECT receipt_id, quarantine_revision, recovery_data FROM {table}
WHERE owner_id = @owner AND receipt_id = @id AND (recovery_data IS NOT NULL OR quarantine_revision IS NOT NULL);";
        _resume = $@"UPDATE {table} SET recovery_data = @data, quarantine_revision = NULL,
    available_at_ms = {ReceiptDialect.Now}
WHERE owner_id = @owner AND receipt_id = @id AND quarantine_revision = @revision
    AND payload IS NOT NULL AND lease_id IS NULL AND completed_at_ms IS NULL AND available_at_ms IS NULL;";
    }

    public async Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string recoveryData, Guid? quarantineRevision,
        TimeSpan retryDelay, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _fail, batch.Owner, batch.Id, batch.LeaseId);
        ReceiptDatabase.AddDuration(command, retryDelay);
        ReceiptDatabase.Add(command, "@cursor", DbType.Int32, cursor);
        ReceiptDatabase.Add(command, "@data", DbType.String, recoveryData, ReceiptDialect.PayloadSize);
        ReceiptDatabase.Add(command, "@revision", DbType.String, (object?)quarantineRevision?.ToString("N") ?? DBNull.Value, 32);
        return await ReceiptDialect.AffectedAsync(command, token) == 1;
    }

    public async Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? afterId, int count, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _list, owner, afterId ?? string.Empty);
        ReceiptDatabase.Add(command, "@count", DbType.Int32, count);
        var page = new List<OutboxRecoveryRow>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            page.Add(Read(reader));
        }
        return page;
    }

    public async Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _find, owner, id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    private static OutboxRecoveryRow Read(DbDataReader reader) => new(reader.GetString(0),
        reader.IsDBNull(1) ? null : Guid.TryParseExact(reader.GetString(1), "N", out var revision) ? revision : Guid.Empty,
        reader.IsDBNull(2) ? null : reader.GetString(2));

    public async Task<bool> TryResumeAsync(string owner, string id, Guid revision, string recoveryData, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _resume, owner, id);
        ReceiptDatabase.Add(command, "@data", DbType.String, recoveryData, ReceiptDialect.PayloadSize);
        ReceiptDatabase.Add(command, "@revision", DbType.String, revision.ToString("N"), 32);
        return await ReceiptDialect.AffectedAsync(command, token) == 1;
    }
}
