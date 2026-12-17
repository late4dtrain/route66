using Late4dTrain.Route66.Execution;
using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Inbox.MongoDb;

/// <summary>Transaction-backed receipts for a replica set or sharded cluster. An injected database remains caller-owned.</summary>
public sealed class MongoDbInboxStore : IInboxStore, IInboxReceiptLookup, IInboxWorkQuery, IReservationDomain, IDisposable
{
    public object ReservationDomain { get; }

    private const int DuplicateKey = 11000;
    private const int WriteConflict = 112;
    private static readonly FilterDefinitionBuilder<BsonDocument> Filter = Builders<BsonDocument>.Filter;
    private static readonly TransactionOptions Options = new(
        readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary, writeConcern: WriteConcern.WMajority);

    private readonly MongoClient? _ownedClient;
    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<BsonDocument> _receipts;

    public MongoDbInboxStore(IMongoDatabase database, string collectionName = "route66_inbox", string? reservationDomain = null)
        : this(new MongoDbInboxStoreOptions { CollectionName = collectionName, ReservationDomain = reservationDomain }, database ?? throw new ArgumentNullException(nameof(database)))
    {
    }

    internal MongoDbInboxStore(MongoDbInboxStoreOptions settings, IMongoDatabase? database)
    {
        if (string.IsNullOrWhiteSpace(settings.CollectionName))
        {
            throw new ArgumentException("An inbox collection name is required.", nameof(settings.CollectionName));
        }

        try
        {
            if (database is null)
            {
                _ownedClient = new MongoClient(settings.ConnectionString);
                database = _ownedClient.GetDatabase(settings.DatabaseName);
            }

            _database = database;
            var servers = database.Client.Settings.Servers.Select(server => server.ToString().ToUpperInvariant())
                .OrderBy(server => server, StringComparer.Ordinal);
            ReservationDomain = DeliveryReservation.ForResource(
                (typeof(IMongoDatabase), database.DatabaseNamespace.DatabaseName, settings.CollectionName),
                string.Join(",", servers), settings.ReservationDomain);
            _receipts = database.GetCollection<BsonDocument>(settings.CollectionName)
                .WithReadPreference(ReadPreference.Primary)
                .WithReadConcern(ReadConcern.Majority)
                .WithWriteConcern(WriteConcern.WMajority);
        }
        catch
        {
            _ownedClient?.Dispose();
            throw;
        }
    }

    public void Dispose() => _ownedClient?.Dispose();

    public async Task InitializeAsync(CancellationToken token)
    {
        var index = new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("_id.owner").Ascending("completedAt").Ascending("_id.id"),
            new CreateIndexOptions { Name = "route66_inbox_completed" });
        await _receipts.Indexes.CreateOneAsync(index, cancellationToken: token);
    }

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completed = Filter.Eq("_id", Key(owner, id)) & Filter.Type("completedAt", BsonType.DateTime);
        return _receipts.Find(completed).AnyAsync(token);
    }

    private static BsonDocument Key(string owner, string id) => new() { ["owner"] = owner, ["id"] = id };

    public async Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var key = Key(owner, id);
        var started = Stopwatch.StartNew();
        var delay = 10;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var reservation = ObjectId.GenerateNewId();
            var session = await _database.Client.StartSessionAsync(cancellationToken: token);
            var transaction = new Transaction(this, session, key, reservation);
            try
            {
                session.StartTransaction(Options);
                await _receipts.InsertOneAsync(session, new BsonDocument
                {
                    ["_id"] = key,
                    ["reservation"] = reservation
                }, cancellationToken: token);
                return transaction;
            }
            catch (MongoException exception) when (exception is
                MongoWriteException { WriteError.Code: DuplicateKey or WriteConflict } or
                MongoCommandException { Code: DuplicateKey or WriteConflict })
            {
                await transaction.DisposeAsync();
                // An in-flight insert can conflict and then roll back. Only an exact committed
                // receipt is a duplicate. Never treat an unrelated unique index as success.
                if (await IsCommittedAsync(owner, id, token))
                {
                    return null;
                }

                if (started.Elapsed >= TimeSpan.FromSeconds(30))
                {
                    throw;
                }

                if (exception is MongoWriteException { WriteError.Code: DuplicateKey } or
                    MongoCommandException { Code: DuplicateKey })
                {
                    // A local commit can precede majority visibility. Cleanup can also
                    // remove an expired receipt between the failed insert and both reads.
                    var local = await _receipts.WithReadConcern(ReadConcern.Local)
                        .Find(Filter.Eq("_id", key)).FirstOrDefaultAsync(token);
                    var canRetry = local is null
                        ? IsReceiptKeyConflict(exception)
                        : local.GetValue("completedAt", BsonNull.Value).IsBsonDateTime;
                    if (!canRetry)
                    {
                        throw;
                    }
                }

                // Retry reservation only, before any handler code has run. Surface sustained
                // contention to normal recovery instead of waiting indefinitely.
                await Task.Delay(delay, token);
                delay = Math.Min(250, delay * 2);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
    }

    private static bool IsReceiptKeyConflict(MongoException exception)
    {
        (BsonDocument? details, string? message) = exception switch
        {
            MongoWriteException write => (write.WriteError.Details, write.WriteError.Message),
            MongoCommandException command => (command.Result, command.ErrorMessage),
            _ => (null, null)
        };
        if (details?.GetValue("keyPattern", BsonNull.Value) is BsonDocument pattern)
        {
            return pattern.ElementCount == 1 && pattern.Contains("_id");
        }

        // InsertOne can expose only errInfo and the server's E11000 text. Require
        // the exact primary index marker so an unrelated unique index fails fast.
        return message?.Contains(" index: _id_ dup key:", StringComparison.Ordinal) == true;
    }

    private static FilterDefinition<BsonDocument> Expired(string owner, TimeSpan retention)
    {
        // MongoDB equality and type predicates can also match individual array elements.
        // Require the same scalar identity, timestamp and reservation on reads and deletes.
        static FilterDefinition<BsonDocument> Scalar(string field, BsonType type) =>
            Filter.Type(field, type) & Filter.Not(Filter.Type(field, BsonType.Array));
        var cutoff = new BsonDocument("$subtract", new BsonArray { "$$NOW", (long)Math.Ceiling(retention.TotalMilliseconds) });
        return Filter.Eq("_id.owner", owner) & Scalar("_id.owner", BsonType.String) & Scalar("_id.id", BsonType.String)
            & Scalar("reservation", BsonType.ObjectId) & Scalar("completedAt", BsonType.DateTime)
            & new BsonDocument("$expr", new BsonDocument("$lte", new BsonArray { "$completedAt", cutoff }));
    }

    public async Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token)
    {
        var sample = await _receipts.Aggregate(new AggregateOptions { Collation = Collation.Simple })
            .Match(Expired(owner, retention)).Group<BsonDocument>(new BsonDocument
            {
                ["_id"] = BsonNull.Value,
                ["count"] = new BsonDocument("$sum", 1),
                ["first"] = new BsonDocument("$min", "$completedAt")
            }).FirstOrDefaultAsync(token);
        return new Diagnostics.WorkSample
        {
            Expired = sample?["count"].ToInt64() ?? 0,
            OldestExpired = sample is null ? null :
                DateTimeOffset.FromUnixTimeMilliseconds(sample["first"].AsBsonDateTime.MillisecondsSinceEpoch +
                    (long)Math.Ceiling(retention.TotalMilliseconds))
        };
    }

    public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        // The server clock is common to every replica. Limit the size of the subsequent $in filter.
        var expired = Expired(owner, retention);
        var candidates = await _receipts.Find(expired, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("completedAt").Ascending("_id.id"))
            .Limit(Math.Min(maxCount, 10_000))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("reservation"))
            .ToListAsync(token);
        if (candidates.Count == 0)
        {
            return 0;
        }

        // A concurrent purge and redelivery can reuse a key. Match the original reservation too.
        var result = await _receipts.DeleteManyAsync(expired & Filter.In("_id", candidates.Select(row => row["_id"]))
            & Filter.In("reservation", candidates.Select(row => row["reservation"])), new DeleteOptions { Collation = Collation.Simple }, token);
        return (int)result.DeletedCount;
    }

    private sealed class Transaction : IInboxTransaction, IMongoDbInboxSession
    {
        private readonly MongoDbInboxStore _store;
        private readonly FilterDefinition<BsonDocument> _reservation;
        private bool _disposed;

        public Transaction(MongoDbInboxStore store, IClientSessionHandle session, BsonDocument key, ObjectId reservation)
        {
            _store = store;
            Session = session;
            _reservation = Filter.Eq("_id", key) & Filter.Eq("reservation", reservation);
        }

        public IClientSessionHandle Session { get; }
        public IMongoDatabase Database => _store._database;

        public async Task CommitAsync(CancellationToken token)
        {
            if (_disposed || !Session.IsInTransaction)
            {
                throw new InvalidOperationException("This inbox transaction has ended.");
            }

            var result = await _store._receipts.UpdateOneAsync(Session, _reservation,
                Builders<BsonDocument>.Update.CurrentDate("completedAt"), cancellationToken: token);
            if (result.MatchedCount != 1)
            {
                throw new InvalidOperationException("The inbox receipt is missing from the handler transaction.");
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await Session.CommitTransactionAsync(token);
                    return;
                }
                catch (MongoException exception) when (exception.HasErrorLabel("UnknownTransactionCommitResult"))
                {
                    // A lost response does not imply rollback. Retry only this commit on the
                    // same session and check this exact reservation before surfacing the error.
                    token.ThrowIfCancellationRequested();
                    if (attempt < 3)
                    {
                        continue;
                    }

                    if (await _store._receipts.Find(_reservation).AnyAsync(token))
                    {
                        return;
                    }

                    throw;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            using (Session)
            {
                if (Session.IsInTransaction)
                {
                    await Session.AbortTransactionAsync(CancellationToken.None);
                }
            }
        }
    }
}
