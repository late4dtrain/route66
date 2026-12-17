using Late4dTrain.Route66.Execution;
using System.Data.Common;
using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Inbox.SqlServer;

/// <summary>SQL Server inbox receipts and enlisted writes on one connection per attempt.</summary>
public sealed class SqlServerInboxStore : IInboxStore, IInboxReceiptLookup, IInboxWorkQuery, IReservationDomain
{
    public object ReservationDomain { get; }

    private readonly ReceiptDatabase _database;
    private readonly string _initialize;
    private readonly string _lookup;
    private readonly string _reserve;
    private readonly string _complete;
    private readonly string _purge;
    private readonly string _expired;

    public SqlServerInboxStore(SqlServerInboxStoreOptions options)
        : this(ReceiptDialect.CreateFactory((options ?? throw new ArgumentNullException(nameof(options))).ConnectionString),
            options.GetNames())
    { }

    public SqlServerInboxStore(Func<DbConnection> factory, SqlServerInboxStoreOptions? options = null)
        : this(factory, (options ?? new SqlServerInboxStoreOptions()).GetNames())
    {
        if (options?.ConnectionString is not null)
        {
            throw new InvalidOperationException("A connection factory conflicts with Store:ConnectionString.");
        }
    }

    internal SqlServerInboxStore(Func<DbConnection> factory, ReceiptDialect names)
    {
        _database = new ReceiptDatabase(factory);
        var table = names.Table;
        ReservationDomain = names.ReservationDomain;
        _initialize = CreateTableScript(names);
        _expired = $@"SELECT {ReceiptDialect.Count}(*), MIN(completed_at_ms) + @duration FROM {table}
WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration;";
        _lookup = $@"SELECT 1 FROM {table} WITH (READCOMMITTED)
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NOT NULL;";
        _reserve = $@"DECLARE @key nvarchar(255) = N'{names.Resource}:' + @owner + N':' + @id, @result int;
EXEC @result = sys.sp_getapplock @Resource = @key, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 inbox receipt lock.', 1;
INSERT INTO {table} (owner_id, receipt_id)
SELECT @owner, @id WHERE NOT EXISTS (SELECT 1 FROM {table} WHERE owner_id = @owner AND receipt_id = @id);";
        _purge = $@"WITH expired AS (
    SELECT TOP (@count) * FROM {table} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE owner_id = @owner AND completed_at_ms <= {ReceiptDialect.Now} - @duration
    ORDER BY completed_at_ms, receipt_id
)
DELETE FROM expired;";
        _complete = $@"UPDATE {table} SET completed_at_ms = {ReceiptDialect.Now}
WHERE owner_id = @owner AND receipt_id = @id AND completed_at_ms IS NULL;";
    }

    /// <summary>Run the script in one transaction, including the schema lock.</summary>
    public static string GetCreateTableScript(SqlServerInboxStoreOptions options) =>
        CreateTableScript((options ?? throw new ArgumentNullException(nameof(options))).GetNames());

    private static string CreateTableScript(ReceiptDialect names) =>
        $@"DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'{names.Resource}', @LockMode = 'Exclusive', @LockOwner = 'Transaction';
IF @result < 0 THROW 50000, 'Could not acquire the Route66 inbox schema lock.', 1;
IF OBJECT_ID(N'{names.Table.Replace("'", "''")}', N'U') IS NULL
    CREATE TABLE {names.Table} (
        owner_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        receipt_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        completed_at_ms bigint NULL,
        PRIMARY KEY (owner_id, receipt_id)
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{names.Table.Replace("'", "''")}') AND QUOTENAME(name) = N'{names.CompletedIndex.Replace("'", "''")}')
    CREATE INDEX {names.CompletedIndex} ON {names.Table}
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
        private readonly SqlServerInboxStore _store;

        public Session(SqlServerInboxStore store, string owner, string id, DbConnection connection, DbTransaction transaction)
            : base(owner, id, connection, transaction) => _store = store;

        public Task CommitAsync(CancellationToken token) =>
            CompleteAsync(_store._complete, null, token);
    }
}
