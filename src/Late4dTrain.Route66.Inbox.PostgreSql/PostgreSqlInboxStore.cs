using Late4dTrain.Route66.Execution;
using System.Data.Common;
using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Inbox.PostgreSql;

/// <summary>PostgreSQL inbox receipts and enlisted writes on one connection per attempt.</summary>
public sealed class PostgreSqlInboxStore : IInboxStore, IInboxReceiptLookup, IInboxWorkQuery, IReservationDomain
{
    public object ReservationDomain { get; }

    private readonly ReceiptDatabase _database;
    private readonly string _initialize;
    private readonly string _lookup;
    private readonly string _reserve;
    private readonly string _complete;
    private readonly string _purge;
    private readonly string _expired;

    public PostgreSqlInboxStore(PostgreSqlInboxStoreOptions options)
        : this(ReceiptDialect.CreateFactory((options ?? throw new ArgumentNullException(nameof(options))).ConnectionString),
            options.GetNames())
    { }

    public PostgreSqlInboxStore(Func<DbConnection> factory, PostgreSqlInboxStoreOptions? options = null)
        : this(factory, (options ?? new PostgreSqlInboxStoreOptions()).GetNames())
    {
        if (options?.ConnectionString is not null)
        {
            throw new InvalidOperationException("A connection factory conflicts with Store:ConnectionString.");
        }
    }

    internal PostgreSqlInboxStore(Func<DbConnection> factory, ReceiptDialect names)
    {
        _database = new ReceiptDatabase(factory);
        var table = names.Table;
        ReservationDomain = names.ReservationDomain;
        _initialize = CreateTableScript(names);
        _expired = $@"SELECT {ReceiptDialect.Count}(*), MIN(completed_at_ms) + @duration FROM {table}
WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration;";
        _lookup = $@"SELECT 1 FROM {table}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NOT NULL;";
        _reserve = $@"INSERT INTO {table} (owner_id, receipt_id) VALUES (@owner, @id)
ON CONFLICT (owner_id, receipt_id) DO NOTHING;";
        _purge = $@"WITH expired AS (
    SELECT owner_id, receipt_id FROM {table}
    WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration
    ORDER BY completed_at_ms, receipt_id LIMIT @count FOR UPDATE SKIP LOCKED
)
DELETE FROM {table} AS receipt USING expired
WHERE receipt.owner_id = expired.owner_id AND receipt.receipt_id = expired.receipt_id;";
        _complete = $@"UPDATE {table} SET completed_at_ms = {ReceiptDialect.Now}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NULL;";
    }

    /// <summary>Run the script in one transaction, including the schema lock.</summary>
    public static string GetCreateTableScript(PostgreSqlInboxStoreOptions options) =>
        CreateTableScript((options ?? throw new ArgumentNullException(nameof(options))).GetNames());

    private static string CreateTableScript(ReceiptDialect names) =>
        $@"SELECT pg_advisory_xact_lock(hashtext(E'{names.Resource}'));
CREATE TABLE IF NOT EXISTS {names.Table} (
    owner_id varchar(64) COLLATE ""C"" NOT NULL,
    receipt_id varchar(64) COLLATE ""C"" NOT NULL,
    completed_at_ms bigint NULL,
    PRIMARY KEY (owner_id, receipt_id)
);
CREATE INDEX IF NOT EXISTS {names.CompletedIndex} ON {names.Table}
    (owner_id, completed_at_ms, receipt_id) WHERE completed_at_ms IS NOT NULL;";

    public Task InitializeAsync(CancellationToken token) => _database.InitializeAsync(_initialize, token);

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token) =>
        _database.ExistsAsync(_lookup, owner, id, token);

    public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        _database.ReserveAsync<IInboxTransaction>(_reserve, owner, id,
            (connection, transaction) => new Session(this, owner, id, connection, transaction), token);

    public Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token) =>
        _database.ReadExpiredAsync(_expired, owner, retention, token);

    public Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token) =>
        _database.PurgeAsync(_purge, owner, retention, maxCount, token);

    private sealed class Session : ReceiptSession, IInboxTransaction, IInboxSession
    {
        private readonly PostgreSqlInboxStore _store;

        public Session(PostgreSqlInboxStore store, string owner, string id, DbConnection connection, DbTransaction transaction)
            : base(owner, id, connection, transaction) => _store = store;

        public Task CommitAsync(CancellationToken token) =>
            CompleteAsync(_store._complete, null, token);
    }
}
