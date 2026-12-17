using System.Data;
using System.Data.Common;
using Late4dTrain.Route66.Outbox;

namespace Late4dTrain.Route66.Relational;

// Linked only into the two relational outbox providers. Each dialect supplies the reservation lock,
// database clock and DELETE ... OUTPUT/RETURNING used for a child's single terminal transition.
internal sealed class OutboxTransactions
{
    private readonly ReceiptDatabase _database;
    private readonly string _reserve;
    private readonly string _find;
    private readonly string _complete;
    private readonly string _commitBatch;
    private readonly string _schedule;
    private readonly string _finishChild;
    private readonly string _finishRecoveredChild;
    private readonly string _lockChild;
    private readonly string _cancel;
    private readonly string _account;
    private volatile object? _location;

    public OutboxTransactions(ReceiptDatabase database, ReceiptDialect names, string reserve, string find,
        string finishChild, string finishRecoveredChild, string lockChild, string cancel)
    {
        _database = database;
        _location = names.DatabaseLocation;
        _reserve = reserve;
        _find = find;
        _finishChild = finishChild;
        _finishRecoveredChild = finishRecoveredChild;
        _lockChild = lockChild;
        _cancel = cancel;
        var table = names.Table;
        const string reserved = @"owner_id = @owner AND receipt_id = @id AND available_at_ms IS NULL
    AND completed_at_ms IS NULL AND pending_children = 0 AND parent_id IS NULL";
        var stage = $"UPDATE {table} SET operation_data = @operation, pending_children = @pending, ";
        _complete = stage + $"completed_at_ms = CASE WHEN @pending = 0 THEN {ReceiptDialect.Now} END WHERE {reserved};";
        _commitBatch = stage + $"payload = @payload, available_at_ms = {ReceiptDialect.Now} WHERE {reserved};";
        _schedule = $@"INSERT INTO {table} (owner_id, receipt_id, parent_id, payload, due_at_ms, available_at_ms)
VALUES (@owner, @id, @parent, @payload, @due, @due);";
        // The parent row serializes concurrent terminal transitions, including the last immediate send.
        _account = $@"UPDATE {table} SET pending_children = pending_children - 1,
    completed_at_ms = CASE WHEN pending_children = 1 AND payload IS NULL THEN {ReceiptDialect.Now} END
WHERE owner_id = @owner AND receipt_id = @id AND pending_children > 0;";
    }

    public Task InitializeAsync(string sql, CancellationToken token) =>
        _database.InitializeAsync(sql, token, connection => _location ??= ReceiptDialect.LocationOf(connection));

    public Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        _database.ReserveAsync<IOutboxTransaction>(_reserve, owner, id,
            (connection, transaction) => new Session(this, owner, id, connection, transaction, ownsTransaction: true), token);

    public async Task<IOutboxTransaction?> BeginBorrowedAsync(string owner, string id, object transaction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A factory may return an already-open connection. Never invoke it here, even to infer its location.
        if (transaction is not DbTransaction borrowed || !ReceiptDialect.Accepts(borrowed))
        {
            throw new InvalidOperationException("The transaction must belong to the configured database provider.");
        }
        var connection = ReceiptDatabase.ActiveConnection(borrowed);
        if (_location is null || !_location.Equals(ReceiptDialect.LocationOf(connection)))
        {
            throw new InvalidOperationException("Use an active transaction on the configured outbox database. Initialize a factory-based store before staging.");
        }

        return await ReceiptDatabase.TryReserveAsync(borrowed, _reserve, owner, id, token)
            ? new Session(this, owner, id, connection, borrowed, ownsTransaction: false)
            : null;
    }

    public async Task<string?> FindOperationAsync(string owner, string id, CancellationToken token)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var command = ReceiptDatabase.Command(connection, _find, owner, id);
        return await command.ExecuteScalarAsync(token) as string;
    }

    public async Task<bool> FinishChildAsync(string owner, string id, string? lease, CancellationToken token, bool keepAudit = false)
    {
        await using var connection = await _database.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var changed = await FinishChildAsync(transaction, owner, id, lease, token, keepAudit);
        await transaction.CommitAsync(token);
        return changed;
    }

    private async Task<bool> FinishChildAsync(DbTransaction transaction, string owner, string id, string? lease,
        CancellationToken token, bool keepAudit = false)
    {
        if (lease is null)
        {
            // Avoid locking already-due work for the lifetime of a caller's transaction.
            // Check the deadline again on DELETE because a competing cancellation can
            // hold the row until after the deadline and then roll back.
            await using var row = ReceiptDatabase.Command(transaction, _lockChild, owner, id);
            if (await row.ExecuteScalarAsync(token) is null)
            {
                return false;
            }
        }

        // A recovered child leaves a payload-free audit until retention. The accounting
        // still happens once and only once, in the same transaction as releasing its lease.
        var sql = lease is null ? _cancel : keepAudit ? _finishRecoveredChild : _finishChild;
        await using var remove = ReceiptDatabase.Command(transaction, sql, owner, id, lease);
        if (await remove.ExecuteScalarAsync(token) is not string parent)
        {
            return false;
        }

        await using var update = ReceiptDatabase.Command(transaction, _account, owner, parent);
        if (await ReceiptDialect.AffectedAsync(update, token) != 1)
        {
            throw new InvalidOperationException("The scheduled message has no pending parent receipt.");
        }

        return true;
    }

    private sealed class Session : ReceiptSession, IOutboxTransaction, IOutboxSession
    {
        private readonly OutboxTransactions _store;
        private readonly string _owner;
        private readonly string _id;

        public Session(OutboxTransactions store, string owner, string id, DbConnection connection,
            DbTransaction transaction, bool ownsTransaction) : base(owner, id, connection, transaction, ownsTransaction)
        {
            _store = store;
            _owner = owner;
            _id = id;
        }

        public Task<bool> CancelAsync(string id, CancellationToken token) =>
            _store.FinishChildAsync(Transaction, _owner, id, null, token);

        public async Task CommitAsync(string? payload, string? operation, IReadOnlyList<OutboxSchedule> schedules, CancellationToken token)
        {
            foreach (var child in schedules)
            {
                // Both providers store milliseconds. Round up to keep sub-millisecond deadlines from firing early.
                var due = child.DueAt.ToUnixTimeMilliseconds();
                if (child.DueAt.Ticks % TimeSpan.TicksPerMillisecond != 0)
                {
                    if (due == DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                    {
                        throw new ArgumentOutOfRangeException(nameof(schedules), "The due time exceeds the store's precision.");
                    }
                    due++;
                }

                await using var command = ReceiptDatabase.Command(Transaction, _store._schedule, _owner, child.Id);
                ReceiptDatabase.Add(command, "@parent", DbType.String, _id);
                ReceiptDatabase.Add(command, "@payload", DbType.String, child.Payload, ReceiptDialect.PayloadSize);
                ReceiptDatabase.Add(command, "@due", DbType.Int64, due);
                if (await ReceiptDialect.AffectedAsync(command, token) != 1)
                {
                    throw new InvalidOperationException("Expected to insert exactly one scheduled message.");
                }
            }

            await CompleteAsync(payload is null ? _store._complete : _store._commitBatch, payload, token, command =>
            {
                ReceiptDatabase.Add(command, "@operation", DbType.String, (object?)operation ?? DBNull.Value, ReceiptDialect.PayloadSize);
                ReceiptDatabase.Add(command, "@pending", DbType.Int32, schedules.Count);
            });
        }
    }
}
