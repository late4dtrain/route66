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
    private readonly string _renew;
    private readonly string _list;
    private readonly string _find;
    private readonly string _resume;
    private readonly string _work;

    public OutboxRecoveryQueries(ReceiptDatabase database, string table, string list)
    {
        _database = database;
        _list = list;
        // Availability moves with each lease and retry. A scheduled child's original deadline
        // stays fixed until delivery, including when the child is in quarantine.
        const string count = ReceiptDialect.Count;
        _work = $@"WITH clock AS (SELECT {ReceiptDialect.Now} AS now_ms)
SELECT {count}(CASE WHEN available_at_ms <= now_ms THEN 1 END),
       MIN(CASE WHEN available_at_ms <= now_ms THEN available_at_ms END),
       {count}(CASE WHEN available_at_ms <= now_ms AND recovery_data IS NOT NULL THEN 1 END),
       MIN(CASE WHEN available_at_ms <= now_ms AND recovery_data IS NOT NULL THEN available_at_ms END),
       MIN(CASE WHEN due_at_ms <= now_ms AND completed_at_ms IS NULL THEN due_at_ms END),
       {count}(CASE WHEN lease_id IS NOT NULL AND available_at_ms > now_ms THEN 1 END),
       {count}(quarantine_revision),
       {count}(CASE WHEN completed_at_ms <= now_ms - @duration THEN 1 END),
       MIN(CASE WHEN completed_at_ms <= now_ms - @duration THEN completed_at_ms END) + @duration
FROM {table} CROSS JOIN clock
WHERE owner_id = @owner AND (available_at_ms IS NOT NULL OR quarantine_revision IS NOT NULL
    OR completed_at_ms <= now_ms - @duration);";
        _renew = $@"UPDATE {table} SET available_at_ms = {ReceiptDialect.Now} + @duration,
    attempt_data = COALESCE(@attempt, attempt_data)
WHERE owner_id = @owner AND receipt_id = @id AND lease_id = @lease AND next_index = @cursor
    AND available_at_ms > {ReceiptDialect.Now} AND payload IS NOT NULL AND completed_at_ms IS NULL
    AND quarantine_revision IS NULL AND (@attempt IS NULL OR attempt_data IS NULL);";
        _fail = $@"UPDATE {table} SET recovery_data = @data, quarantine_revision = @revision, attempt_data = NULL,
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

    public async Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _work, owner);
        ReceiptDatabase.AddDuration(command, retention);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing outbox aggregate.");
        return new Diagnostics.WorkSample
        {
            Due = reader.GetInt64(0),
            OldestDue = ReceiptDatabase.Instant(reader, 1),
            EligibleRetries = reader.GetInt64(2),
            OldestEligibleRetry = ReceiptDatabase.Instant(reader, 3),
            OldestOverdueSchedule = ReceiptDatabase.Instant(reader, 4),
            Leased = reader.GetInt64(5),
            Quarantined = reader.GetInt64(6),
            Expired = reader.GetInt64(7),
            OldestExpired = ReceiptDatabase.Instant(reader, 8)
        };
    }

    public async Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan leaseDuration, string? attemptData, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _renew, batch.Owner, batch.Id, batch.LeaseId);
        ReceiptDatabase.AddDuration(command, leaseDuration);
        ReceiptDatabase.Add(command, "@cursor", DbType.Int32, cursor);
        ReceiptDatabase.Add(command, "@attempt", DbType.String, (object?)attemptData ?? DBNull.Value, ReceiptDialect.PayloadSize);
        return await ReceiptDialect.AffectedAsync(command, token) == 1;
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
