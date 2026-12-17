using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

/// <summary>Transactional outbox for a MongoDB replica set or sharded cluster. An injected database remains caller-owned.</summary>
public sealed class MongoDbOutboxStore : IOutboxStore, IOutboxReceiptLookup, IDisposable
{
    private const int DuplicateKey = 11000;
    private const int WriteConflict = 112;

    private static readonly FilterDefinitionBuilder<BsonDocument> Filter = Builders<BsonDocument>.Filter;
    private static readonly UpdateDefinitionBuilder<BsonDocument> Update = Builders<BsonDocument>.Update;
    private static readonly TransactionOptions Options = new(
        readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary, writeConcern: WriteConcern.WMajority);

    private readonly MongoClient? _ownedClient;
    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<BsonDocument> _receipts;

    public MongoDbOutboxStore(IMongoDatabase database, string collectionName = "route66_outbox")
        : this(new MongoDbOutboxStoreOptions { CollectionName = collectionName }, database ?? throw new ArgumentNullException(nameof(database)))
    {
    }

    internal MongoDbOutboxStore(MongoDbOutboxStoreOptions settings, IMongoDatabase? database)
    {
        if (string.IsNullOrWhiteSpace(settings.CollectionName))
        {
            throw new ArgumentException("An outbox collection name is required.", nameof(settings.CollectionName));
        }

        try
        {
            if (database is null)
            {
                _ownedClient = new MongoClient(settings.ConnectionString);
                database = _ownedClient.GetDatabase(settings.DatabaseName);
            }

            _database = database;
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
        // Creating the indexes also creates the collection, outside any handler transaction.
        await _receipts.Indexes.CreateManyAsync(new[]
        {
            Index("availableAt", "route66_pending"),
            Index("completedAt", "route66_completed")
        }, cancellationToken: token);
    }

    private static CreateIndexModel<BsonDocument> Index(string field, string name) =>
        new(Builders<BsonDocument>.IndexKeys.Ascending("_id.owner").Ascending(field).Ascending("_id.id"),
            new CreateIndexOptions<BsonDocument> { Name = name, PartialFilterExpression = Filter.Type(field, BsonType.DateTime) });

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var committed = Filter.Eq("_id", Key(owner, id)) &
            (Filter.Type("availableAt", BsonType.DateTime) | Filter.Type("completedAt", BsonType.DateTime));
        return _receipts.Find(committed).AnyAsync(token);
    }

    public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var key = Key(owner, id);
        var receipt = new BsonDocument
        {
            ["_id"] = key,
            ["reservationId"] = Guid.NewGuid().ToString("N"),
            ["nextIndex"] = 0
        };
        var session = await _database.Client.StartSessionAsync(cancellationToken: token);
        var transaction = new Transaction(this, session, receipt);
        try
        {
            session.StartTransaction(Options);
            await _receipts.InsertOneAsync(session, receipt, cancellationToken: token);
            return transaction;
        }
        catch (MongoException exception) when (exception is
            MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey } or
            MongoWriteException { WriteError.Code: WriteConflict } or
            MongoCommandException { Code: DuplicateKey or WriteConflict })
        {
            await transaction.DisposeAsync();
            // An unrelated unique index or a concurrent writer that rolled back is not proof
            // of delivery. Verify this specific receipt outside the failed transaction.
            if (await IsCommittedAsync(owner, id, token))
            {
                return null;
            }

            throw;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var identity = id is null ? Filter.Eq("_id.owner", owner) : Filter.Eq("_id", Key(owner, id));
        var leaseId = Guid.NewGuid().ToString("N");
        var receipt = await _receipts.FindOneAndUpdateAsync(
            identity & Due("availableAt", TimeSpan.Zero), AvailableAfter(leaseDuration, leaseId),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                Sort = Builders<BsonDocument>.Sort.Ascending("availableAt").Ascending("_id.id"),
                ReturnDocument = ReturnDocument.After
            }, token);

        return receipt is null ? null : new OutboxBatch(owner, receipt["_id"]["id"].AsString, leaseId,
            receipt["payload"].AsString, receipt["nextIndex"].AsInt32);
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        var update = Update.Set("nextIndex", nextIndex);
        if (completed)
        {
            update = update.Unset("payload").Unset("availableAt").Unset("leaseId").CurrentDate("completedAt");
        }

        var result = await _receipts.UpdateOneAsync(Owned(batch) & Filter.Eq("nextIndex", nextIndex - 1), update,
            cancellationToken: token);
        return result.MatchedCount == 1;
    }

    public async Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token)
    {
        await _receipts.UpdateOneAsync(Owned(batch), AvailableAfter(delay, null), cancellationToken: token);
    }

    public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        var expired = Filter.Eq("_id.owner", owner) & Due("completedAt", retention);
        // Keep the subsequent $in command below MongoDB's BSON limit even for large batch sizes.
        var candidates = await _receipts.Find(expired)
            .Sort(Builders<BsonDocument>.Sort.Ascending("completedAt").Ascending("_id.id"))
            .Limit(Math.Min(maxCount, 10_000))
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(token);
        if (candidates.Count == 0)
        {
            return 0;
        }

        // Recheck completion at delete time in case another cleaner removed a receipt
        // and a new delivery has since reused the same key.
        var result = await _receipts.DeleteManyAsync(expired & Filter.In("_id", candidates.Select(c => c["_id"])), token);
        return (int)result.DeletedCount;
    }

    private static BsonDocument Key(string owner, string id) => new() { ["owner"] = owner, ["id"] = id };

    private static FilterDefinition<BsonDocument> Owned(OutboxBatch batch) =>
        Filter.Eq("_id", Key(batch.Owner, batch.Id)) & Filter.Eq("leaseId", batch.LeaseId);

    // Use the server's clock for claims, lease expiry, deferral and cleanup on all workers.
    private static FilterDefinition<BsonDocument> Due(string field, TimeSpan age)
    {
        var cutoff = new BsonDocument("$subtract", new BsonArray { "$$NOW", Milliseconds(age) });
        var due = new BsonDocument("$lte", new BsonArray { "$" + field, cutoff });
        return Filter.Type(field, BsonType.DateTime) & new BsonDocument("$expr", due);
    }

    private static UpdateDefinition<BsonDocument> AvailableAfter(TimeSpan delay, string? leaseId)
    {
        var values = new BsonDocument
        {
            ["availableAt"] = new BsonDocument("$add", new BsonArray { "$$NOW", Milliseconds(delay) }),
            ["leaseId"] = leaseId ?? "$$REMOVE"
        };
        return Update.Pipeline(new[] { new BsonDocument("$set", values) });
    }

    private static long Milliseconds(TimeSpan duration) => (long)Math.Ceiling(duration.TotalMilliseconds);

    private sealed class Transaction : IOutboxTransaction, IMongoDbOutboxSession
    {
        private readonly MongoDbOutboxStore _store;
        private readonly FilterDefinition<BsonDocument> _reservation;
        private bool _disposed;

        public Transaction(MongoDbOutboxStore store, IClientSessionHandle session, BsonDocument receipt)
        {
            _store = store;
            Session = session;
            _reservation = Filter.Eq("_id", receipt["_id"]) & Filter.Eq("reservationId", receipt["reservationId"]);
        }

        public IMongoDatabase Database => _store._database;
        public IClientSessionHandle Session { get; }

        public async Task CommitAsync(string? payload, CancellationToken token)
        {
            if (_disposed || !Session.IsInTransaction)
            {
                throw new InvalidOperationException("This outbox transaction has ended.");
            }

            var update = payload is null
                ? Update.CurrentDate("completedAt")
                : Update.Set("payload", payload).CurrentDate("availableAt");
            var result = await _store._receipts.UpdateOneAsync(Session, _reservation, update, cancellationToken: token);
            if (result.MatchedCount != 1)
            {
                throw new InvalidOperationException("The outbox receipt is missing from the handler transaction.");
            }

            // A lost response can mean the commit succeeded. Retry only that commit on this
            // session, then consult a primary majority read for this exact reservation.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await Session.CommitTransactionAsync(token);
                    return;
                }
                catch (MongoException exception) when (exception.HasErrorLabel("UnknownTransactionCommitResult"))
                {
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
