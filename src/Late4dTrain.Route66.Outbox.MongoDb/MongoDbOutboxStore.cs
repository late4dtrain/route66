using Late4dTrain.Route66.Execution;
using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

/// <summary>Transactional outbox for a MongoDB replica set or sharded cluster. An injected database remains caller-owned.</summary>
public sealed class MongoDbOutboxStore : IBorrowedOutboxStore, IOutboxRecoveryStore, IOutboxLeaseStore, IOutboxReceiptLookup, IOutboxWorkQuery, IReservationDomain, IDisposable
{
    public object ReservationDomain { get; }

    private const int DuplicateKey = 11000;
    private const int WriteConflict = 112;

    private static readonly FilterDefinitionBuilder<BsonDocument> Filter = Builders<BsonDocument>.Filter;
    private static readonly UpdateDefinitionBuilder<BsonDocument> Update = Builders<BsonDocument>.Update;
    private static readonly FilterDefinition<BsonDocument> Parent =
        Scalar("reservationId", BsonType.String) & Scalar("outstanding", BsonType.Int32);
    private static readonly FilterDefinition<BsonDocument> PendingParent =
        Parent & Filter.Gt("outstanding", 0);
    private static readonly FilterDefinition<BsonDocument> CompletedParent =
        Parent & Filter.Eq("outstanding", 0) & Scalar("completedAt", BsonType.DateTime);
    private static readonly FilterDefinition<BsonDocument> ScheduledChild =
        Scalar("parentId", BsonType.String) & Scalar("parentReservationId", BsonType.String) & Scalar("dueAt", BsonType.DateTime);
    private static readonly FilterDefinition<BsonDocument> Dispatchable =
        Scalar("payload", BsonType.String) & Scalar("nextIndex", BsonType.Int32)
        & ((PendingParent & Filter.Exists("dueAt", false)) | ScheduledChild);
    private static readonly FilterDefinition<BsonDocument> RecoveryData = Scalar("recoveryData", BsonType.String);
    private static readonly FilterDefinition<BsonDocument> NotQuarantined = Filter.Exists("quarantineRevision", false);
    private static readonly FilterDefinition<BsonDocument> Claimable =
        Dispatchable & NotQuarantined & (Filter.Exists("recoveryData", false) | RecoveryData)
        & (Filter.Exists("attemptData", false) | Scalar("attemptData", BsonType.String));
    private static readonly TransactionOptions Options = new(
        readConcern: ReadConcern.Snapshot, readPreference: ReadPreference.Primary, writeConcern: WriteConcern.WMajority);

    private readonly MongoClient? _ownedClient;
    private readonly IMongoDatabase _database;
    private readonly IMongoCollection<BsonDocument> _receipts;

    public MongoDbOutboxStore(IMongoDatabase database, string collectionName = "route66_outbox", string? reservationDomain = null)
        : this(new MongoDbOutboxStoreOptions { CollectionName = collectionName, ReservationDomain = reservationDomain }, database ?? throw new ArgumentNullException(nameof(database)))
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
        // Creating the indexes also creates the collection, outside any handler transaction.
        await _receipts.Indexes.CreateManyAsync(new[]
        {
            Index("availableAt", "route66_pending"),
            Index("completedAt", "route66_completed"),
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("_id.owner").Ascending("_id.id"),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = "route66_quarantine",
                    PartialFilterExpression = Filter.Exists("quarantineRevision"),
                    Collation = Collation.Simple
                })
        }, cancellationToken: token);
    }

    private static CreateIndexModel<BsonDocument> Index(string field, string name) =>
        new(Builders<BsonDocument>.IndexKeys.Ascending("_id.owner").Ascending(field).Ascending("_id.id"),
            new CreateIndexOptions<BsonDocument> { Name = name, PartialFilterExpression = Filter.Type(field, BsonType.DateTime) });

    // MongoDB predicates also match elements inside arrays. A count such as [1] would allow
    // delivery but fail the arithmetic checkpoint, causing every retry to send again.
    private static FilterDefinition<BsonDocument> Scalar(string field, BsonType type) =>
        Filter.Type(field, type) & Filter.Not(Filter.Type(field, BsonType.Array));

    // An array such as ["orders", "billing"] matches either individual owner in MongoDB.
    // Reject malformed keys consistently before measuring, claiming or deleting any row.
    private static FilterDefinition<BsonDocument> ForOwner(string owner) =>
        Filter.Eq("_id.owner", owner) & Scalar("_id.owner", BsonType.String) & Scalar("_id.id", BsonType.String);

    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var committed = Filter.Eq("_id", Key(owner, id)) & (PendingParent | CompletedParent);
        return _receipts.Find(committed).AnyAsync(token);
    }

    public async Task<string?> FindOperationAsync(string owner, string id, CancellationToken token)
    {
        var receipt = await _receipts.Find(Filter.Eq("_id", Key(owner, id)) & (PendingParent | CompletedParent) & Scalar("operation", BsonType.String))
            .Project(Builders<BsonDocument>.Projection.Include("operation")).FirstOrDefaultAsync(token);
        return receipt?["operation"].AsString;
    }

    private static BsonDocument Reserve(BsonDocument key) => new()
    {
        ["_id"] = key,
        ["reservationId"] = Guid.NewGuid().ToString("N"),
        ["nextIndex"] = 0
    };

    public async Task<IOutboxTransaction?> BeginBorrowedAsync(string owner, string id, object transaction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (transaction is not IClientSessionHandle session || !ReferenceEquals(session.Client, _database.Client)
            || !session.IsInTransaction)
        {
            throw new InvalidOperationException("Staging requires an active transaction on the configured MongoDB client.");
        }

        // A duplicate insert can abort a MongoDB transaction. Leave recovery and rollback to
        // the caller and never retry any part of its transaction or consult a second session.
        var receipt = Reserve(Key(owner, id));
        try
        {
            await _receipts.InsertOneAsync(session, receipt, cancellationToken: token);
            return new Transaction(this, session, receipt, borrowed: true);
        }
        catch (MongoException error) when (IsDuplicate(error) && IsReceiptKeyConflict(error))
        {
            return null;
        }
    }

    public async Task<IOutboxTransaction?> BeginAsync(string owner, string id, CancellationToken token)
    {
        var key = Key(owner, id);
        var started = Stopwatch.StartNew();
        var delay = 10;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var receipt = Reserve(key);
            var session = await _database.Client.StartSessionAsync(cancellationToken: token);
            var transaction = new Transaction(this, session, receipt);
            try
            {
                session.StartTransaction(Options);
                await _receipts.InsertOneAsync(session, receipt, cancellationToken: token);
                return transaction;
            }
            catch (MongoException exception) when (IsDuplicate(exception) || exception is
                MongoWriteException { WriteError.Code: WriteConflict } or
                MongoCommandException { Code: WriteConflict })
            {
                await transaction.DisposeAsync();
                // A reservation can lose a race with a writer that later rolls back.
                // Only a majority read of the exact committed receipt permits skipping.
                if (await IsCommittedAsync(owner, id, token))
                {
                    return null;
                }

                if (started.Elapsed >= TimeSpan.FromSeconds(30))
                {
                    throw;
                }

                if (IsDuplicate(exception))
                {
                    // A commit may still be propagating. If the row vanished, only a primary
                    // key conflict can result from concurrent cleanup of this receipt.
                    var local = await _receipts.WithReadConcern(ReadConcern.Local)
                        .Find(Filter.Eq("_id", key))
                        .Project(Builders<BsonDocument>.Projection.Include("reservationId").Include("outstanding").Include("completedAt"))
                        .FirstOrDefaultAsync(token);
                    var canRetry = local is null
                        ? IsReceiptKeyConflict(exception)
                        : local.TryGetValue("reservationId", out var reservation) && reservation.IsString
                            && local.TryGetValue("outstanding", out var count) && count.IsInt32
                            && (count.AsInt32 > 0 || count.AsInt32 == 0 && local.TryGetValue("completedAt", out var completed) && completed.IsBsonDateTime);
                    if (!canRetry)
                    {
                        throw;
                    }
                }

                // No handler has run yet, and the previous session is already disposed.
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

    private static bool IsDuplicate(MongoException error) => error is
        MongoWriteException { WriteError.Category: ServerErrorCategory.DuplicateKey } or
        MongoCommandException { Code: DuplicateKey };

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

    public async Task<OutboxBatch?> ClaimAsync(string owner, string? id, TimeSpan leaseDuration, CancellationToken token)
    {
        var identity = id is null ? ForOwner(owner) : Filter.Eq("_id", Key(owner, id));
        var leaseId = Guid.NewGuid().ToString("N");
        var receipt = await _receipts.FindOneAndUpdateAsync(
            identity & Due("availableAt", TimeSpan.Zero) & Claimable, AvailableAfter(leaseDuration, leaseId),
            new FindOneAndUpdateOptions<BsonDocument>
            {
                Collation = Collation.Simple,
                Sort = Builders<BsonDocument>.Sort.Ascending("availableAt").Ascending("_id.id"),
                ReturnDocument = ReturnDocument.After
            }, token);

        return receipt is null ? null : new OutboxBatch(owner, receipt["_id"]["id"].AsString, leaseId,
            receipt["payload"].AsString, receipt["nextIndex"].AsInt32,
            receipt.TryGetValue("dueAt", out var due) ? DateTimeOffset.FromUnixTimeMilliseconds(due.AsBsonDateTime.MillisecondsSinceEpoch) : null,
            receipt.TryGetValue("recoveryData", out var data) ? data.AsString : null,
            receipt.TryGetValue("attemptData", out var attempt) ? attempt.AsString : null);
    }

    public async Task<bool> TryRenewAsync(OutboxBatch batch, int cursor, TimeSpan leaseDuration, string? attemptData, CancellationToken token)
    {
        var match = Owned(batch) & Claimable & Filter.Eq("nextIndex", cursor)
            & Scalar("leaseId", BsonType.String) & Filter.Exists("completedAt", false);
        if (attemptData is not null) match &= Filter.Exists("attemptData", false);
        var result = await _receipts.UpdateOneAsync(match, AvailableAfter(leaseDuration, batch.LeaseId, attemptData),
            new UpdateOptions { Collation = Collation.Simple }, token);
        return result.MatchedCount == 1;
    }

    public async Task<bool> AdvanceAsync(OutboxBatch batch, int nextIndex, bool completed, CancellationToken token)
    {
        var expected = Owned(batch) & Filter.Eq("nextIndex", nextIndex - 1);
        if (batch.DueAt.HasValue)
        {
            // Each scheduled document contains exactly one message.
            return completed && nextIndex == 1 && await FinishChildAsync(expected, token, batch.RecoveryData is not null);
        }

        var update = completed ? FinishWork(nextIndex) : Update.Set("nextIndex", nextIndex).Unset("attemptData");
        var result = await _receipts.UpdateOneAsync(expected & PendingParent, update,
            cancellationToken: token);
        return result.MatchedCount == 1;
    }

    public Task<bool> CancelAsync(string owner, string id, CancellationToken token) =>
        FinishChildAsync(Cancellable(owner, id), token);

    private static FilterDefinition<BsonDocument> Cancellable(string owner, string id) =>
        Filter.Eq("_id", Key(owner, id)) & Filter.Exists("leaseId", false) & Filter.Exists("recoveryData", false)
        & NotQuarantined & Future("dueAt");

    private async Task<bool> FinishChildAsync(FilterDefinition<BsonDocument> expected, CancellationToken token, bool keepAudit = false)
    {
        // Only retry this bookkeeping transaction. The transport send has already happened.
        using var session = await _database.Client.StartSessionAsync(cancellationToken: token);
        return await session.WithTransactionAsync((active, ct) => FinishChildAsync(active, expected, ct, keepAudit), Options, token);
    }

    private async Task<bool> FinishChildAsync(IClientSessionHandle session, FilterDefinition<BsonDocument> expected,
        CancellationToken token, bool keepAudit = false)
    {
        // Keep a payload-free completion marker for a recovered child. The existing purge
        // path removes it under the same retention and reservation fencing as other receipts.
        var child = keepAudit
            ? await _receipts.FindOneAndUpdateAsync(session, expected & ScheduledChild,
                Update.Set("reservationId", Guid.NewGuid().ToString("N")).Set("outstanding", 0).Set("nextIndex", 1)
                    .CurrentDate("completedAt").Unset("availableAt").Unset("leaseId").Unset("payload").Unset("attemptData"),
                cancellationToken: token)
            : await _receipts.FindOneAndDeleteAsync(session, expected & ScheduledChild, cancellationToken: token);
        if (child is null)
        {
            return false;
        }

        // Completion and decrement are one atomic change. A stale lease or a repeated cancellation
        // never reaches the parent, even after the operation key has been reused.
        var parent = Key(child["_id"]["owner"].AsString, child["parentId"].AsString);
        var result = await _receipts.UpdateOneAsync(session, Filter.Eq("_id", parent)
            & Filter.Eq("reservationId", child["parentReservationId"]) & PendingParent,
            FinishWork(null), cancellationToken: token);
        if (result.MatchedCount != 1)
        {
            throw new InvalidOperationException("The scheduled outbox message no longer matches its parent receipt.");
        }
        return true;
    }

    // The immediate batch and every child count once. Only the final completion starts retention.
    private static UpdateDefinition<BsonDocument> FinishWork(int? immediateCursor)
    {
        var values = new BsonDocument
        {
            ["outstanding"] = new BsonDocument("$subtract", new BsonArray { "$outstanding", 1 }),
            ["completedAt"] = new BsonDocument("$cond", new BsonArray
            {
                new BsonDocument("$eq", new BsonArray { "$outstanding", 1 }), "$$NOW", "$$REMOVE"
            })
        };
        if (immediateCursor is { } cursor)
        {
            values["nextIndex"] = cursor;
            values["payload"] = values["availableAt"] = values["leaseId"] = values["attemptData"] = "$$REMOVE";
        }
        return Update.Pipeline(new[] { new BsonDocument("$set", values) });
    }

    public async Task DeferAsync(OutboxBatch batch, TimeSpan delay, CancellationToken token)
    {
        await _receipts.UpdateOneAsync(Owned(batch), AvailableAfter(delay, null), cancellationToken: token);
    }

    public async Task<bool> TryFailAsync(OutboxBatch batch, int cursor, string recoveryData, Guid? quarantineRevision,
        TimeSpan retryDelay, CancellationToken token)
    {
        var values = new BsonDocument
        {
            ["recoveryData"] = new BsonDocument("$literal", recoveryData),
            ["attemptData"] = "$$REMOVE",
            ["leaseId"] = "$$REMOVE",
            ["quarantineRevision"] = quarantineRevision?.ToString("N") ?? "$$REMOVE",
            ["availableAt"] = quarantineRevision.HasValue
                ? new BsonString("$$REMOVE")
                : new BsonDocument("$add", new BsonArray { "$$NOW", Milliseconds(retryDelay) })
        };
        var result = await _receipts.UpdateOneAsync(Owned(batch) & Filter.Eq("nextIndex", cursor),
            Update.Pipeline(new[] { new BsonDocument("$set", values) }), cancellationToken: token);
        return result.MatchedCount == 1;
    }

    private static readonly ProjectionDefinition<BsonDocument> RecoveryFields =
        Builders<BsonDocument>.Projection.Include("recoveryData").Include("quarantineRevision");

    private static OutboxRecoveryRow ReadRecovery(BsonDocument row)
    {
        Guid? revision = null;
        if (row.TryGetValue("quarantineRevision", out var marker))
        {
            revision = marker.IsString && Guid.TryParseExact(marker.AsString, "N", out var parsed) ? parsed : Guid.Empty;
        }
        return new OutboxRecoveryRow(row["_id"]["id"].AsString, revision,
            row.TryGetValue("recoveryData", out var data) && data.IsString ? data.AsString : null);
    }

    public async Task<IReadOnlyList<OutboxRecoveryRow>> ListQuarantinedAsync(string owner, string? afterId, int count, CancellationToken token)
    {
        if (count <= 0)
        {
            return Array.Empty<OutboxRecoveryRow>();
        }
        var match = ForOwner(owner) & Filter.Exists("quarantineRevision") & Filter.Gt("_id.id", afterId ?? string.Empty);
        var rows = await _receipts.Find(match, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("_id.id")).Limit(count)
            .Project(RecoveryFields).ToListAsync(token);
        return rows.Select(ReadRecovery).ToArray();
    }

    public async Task<OutboxRecoveryRow?> FindRecoveryAsync(string owner, string id, CancellationToken token)
    {
        var match = Filter.Eq("_id", Key(owner, id)) & (Filter.Exists("recoveryData") | Filter.Exists("quarantineRevision"));
        var row = await _receipts.Find(match, new FindOptions { Collation = Collation.Simple })
            .Project(RecoveryFields).FirstOrDefaultAsync(token);
        return row is null ? null : ReadRecovery(row);
    }

    public async Task<bool> TryResumeAsync(string owner, string id, Guid revision, string recoveryData, CancellationToken token)
    {
        var match = Filter.Eq("_id", Key(owner, id)) & Filter.Eq("quarantineRevision", revision.ToString("N"))
            & Scalar("quarantineRevision", BsonType.String) & Filter.Exists("leaseId", false) &
            Filter.Exists("availableAt", false) & RecoveryData & Dispatchable;
        var result = await _receipts.UpdateOneAsync(match, Update.Set("recoveryData", recoveryData)
            .Unset("quarantineRevision").CurrentDate("availableAt"), cancellationToken: token);
        return result.MatchedCount == 1;
    }

    public async Task<Diagnostics.WorkSample> ReadWorkAsync(string owner, TimeSpan retention, CancellationToken token)
    {
        // Reuse the worker's scalar checks and server clock. Only aggregate results leave the database.
        static BsonDocument Is(string field, string type) =>
            new("$eq", new BsonArray { new BsonDocument("$type", field), type });
        static BsonDocument And(params BsonDocument[] conditions) => new("$and", new BsonArray(conditions));
        static BsonDocument Count(BsonDocument test) =>
            new("$sum", new BsonDocument("$cond", new BsonArray { test, 1, 0 }));
        static BsonDocument First(BsonDocument test, string field) =>
            new("$min", new BsonDocument("$cond", new BsonArray { test, field, BsonNull.Value }));

        // The quarantine marker wins even if an inconsistent record retains a stale
        // lease or completion time. Neither worker nor cleanup can claim that row.
        var active = Is("$quarantineRevision", "missing");
        var dispatchable = And(active, Is("$availableAt", "date"), Is("$payload", "string"));
        var due = And(dispatchable,
            new BsonDocument("$lte", new BsonArray { "$availableAt", "$$NOW" }));
        var retries = And(due, Is("$recoveryData", "string"));
        var overdue = And(Is("$dueAt", "date"), Is("$completedAt", "missing"),
            new BsonDocument("$lte", new BsonArray { "$dueAt", "$$NOW" }));
        var leased = And(dispatchable, Is("$leaseId", "string"), new BsonDocument("$gt", new BsonArray { "$availableAt", "$$NOW" }));
        var expired = And(active, Is("$completedAt", "date"), new BsonDocument("$eq", new BsonArray { "$outstanding", 0 }));
        var match = ForOwner(owner)
            & ((Claimable & Scalar("availableAt", BsonType.DateTime)) | Filter.Exists("quarantineRevision")
                | (CompletedParent & NotQuarantined & Due("completedAt", retention)));
        var sample = await _receipts.Aggregate(new AggregateOptions { Collation = Collation.Simple })
            .Match(match).Group<BsonDocument>(new BsonDocument
            {
                ["_id"] = BsonNull.Value,
                ["due"] = Count(due),
                ["first"] = First(due, "$availableAt"),
                ["retry"] = Count(retries),
                ["firstRetry"] = First(retries, "$availableAt"),
                ["overdue"] = First(overdue, "$dueAt"),
                ["leased"] = Count(leased),
                ["active"] = Count(active),
                ["total"] = new BsonDocument("$sum", 1),
                ["expired"] = Count(expired),
                ["completed"] = First(expired, "$completedAt")
            }).FirstOrDefaultAsync(token);
        long Number(string field) => sample?[field].ToInt64() ?? 0;
        DateTimeOffset? Time(string field) => sample?[field] is BsonDateTime time
            ? DateTimeOffset.FromUnixTimeMilliseconds(time.MillisecondsSinceEpoch) : null;
        return new Diagnostics.WorkSample
        {
            Due = Number("due"),
            OldestDue = Time("first"),
            EligibleRetries = Number("retry"),
            OldestEligibleRetry = Time("firstRetry"),
            OldestOverdueSchedule = Time("overdue"),
            Leased = Number("leased"),
            Quarantined = Number("total") - Number("active"),
            Expired = Number("expired"),
            OldestExpired = Time("completed")?.AddMilliseconds(Milliseconds(retention))
        };
    }

    public async Task<int> PurgeAsync(string owner, TimeSpan retention, int maxCount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return 0;
        }

        var expired = ForOwner(owner) & CompletedParent & NotQuarantined & Due("completedAt", retention);
        // Keep the subsequent $in command below MongoDB's BSON limit even for large batch sizes.
        var candidates = await _receipts.Find(expired, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("completedAt").Ascending("_id.id"))
            .Limit(Math.Min(maxCount, 10_000))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("reservationId"))
            .ToListAsync(token);
        if (candidates.Count == 0)
        {
            return 0;
        }

        // A concurrent purge can remove the original receipt and a new transaction
        // can commit under the same key before this delete. Fence by reservation too.
        var result = await _receipts.DeleteManyAsync(expired & Filter.In("_id", candidates.Select(c => c["_id"]))
            & Filter.In("reservationId", candidates.Select(c => c["reservationId"])), new DeleteOptions { Collation = Collation.Simple }, token);
        return (int)result.DeletedCount;
    }

    private static BsonDocument Key(string owner, string id) => new() { ["owner"] = owner, ["id"] = id };

    private static FilterDefinition<BsonDocument> Owned(OutboxBatch batch) =>
        Filter.Eq("_id", Key(batch.Owner, batch.Id)) & Filter.Eq("leaseId", batch.LeaseId) & Future("availableAt");

    private static FilterDefinition<BsonDocument> Future(string field) =>
        Scalar(field, BsonType.DateTime) & new BsonDocument("$expr",
            new BsonDocument("$gt", new BsonArray { "$" + field, "$$NOW" }));

    // Use the server's clock for claims, lease expiry, deferral and cleanup on all workers.
    private static FilterDefinition<BsonDocument> Due(string field, TimeSpan age)
    {
        var cutoff = new BsonDocument("$subtract", new BsonArray { "$$NOW", Milliseconds(age) });
        var due = new BsonDocument("$lte", new BsonArray { "$" + field, cutoff });
        return Scalar(field, BsonType.DateTime) & new BsonDocument("$expr", due);
    }

    private static UpdateDefinition<BsonDocument> AvailableAfter(TimeSpan delay, string? leaseId, string? attemptData = null)
    {
        var values = new BsonDocument
        {
            ["availableAt"] = new BsonDocument("$add", new BsonArray { "$$NOW", Milliseconds(delay) }),
            ["leaseId"] = leaseId ?? "$$REMOVE"
        };
        if (attemptData is not null) values["attemptData"] = new BsonDocument("$literal", attemptData);
        return Update.Pipeline(new[] { new BsonDocument("$set", values) });
    }

    private static long Milliseconds(TimeSpan duration) => (long)Math.Ceiling(duration.TotalMilliseconds);

    private sealed class Transaction : IOutboxTransaction, IMongoDbOutboxSession
    {
        private readonly MongoDbOutboxStore _store;
        private readonly FilterDefinition<BsonDocument> _reservation;
        private readonly BsonDocument _receipt;
        private readonly bool _borrowed;
        private bool _disposed;

        public Transaction(MongoDbOutboxStore store, IClientSessionHandle session, BsonDocument receipt, bool borrowed = false)
        {
            _store = store;
            Session = session;
            _receipt = receipt;
            _borrowed = borrowed;
            _reservation = Filter.Eq("_id", receipt["_id"]) & Filter.Eq("reservationId", receipt["reservationId"]);
        }

        public IMongoDatabase Database => _store._database;
        public IClientSessionHandle Session { get; }

        private string Owner => _receipt["_id"]["owner"].AsString;

        private void EnsureActive()
        {
            if (_disposed || !Session.IsInTransaction)
            {
                throw new InvalidOperationException("This outbox transaction has ended.");
            }
        }

        public Task<bool> CancelAsync(string id, CancellationToken token)
        {
            EnsureActive();
            return _store.FinishChildAsync(Session, Cancellable(Owner, id), token);
        }

        public async Task CommitAsync(string? payload, string? operation, IReadOnlyList<OutboxSchedule> schedules, CancellationToken token)
        {
            EnsureActive();
            token.ThrowIfCancellationRequested();
            var outstanding = checked(schedules.Count + (payload is null ? 0 : 1));
            var update = Update.Set("outstanding", outstanding);
            if (operation is not null)
            {
                update = update.Set("operation", operation);
            }
            if (payload is not null)
            {
                update = update.Set("payload", payload).CurrentDate("availableAt");
            }
            if (outstanding == 0)
            {
                update = update.CurrentDate("completedAt");
            }
            var result = await _store._receipts.UpdateOneAsync(Session, _reservation, update, cancellationToken: token);
            if (result.MatchedCount != 1)
            {
                throw new InvalidOperationException("The outbox receipt is missing from the transaction.");
            }
            if (schedules.Count != 0)
            {
                await _store._receipts.InsertManyAsync(Session, schedules.Select(Child), cancellationToken: token);
            }
            token.ThrowIfCancellationRequested();
            if (_borrowed)
            {
                return;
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

        private BsonDocument Child(OutboxSchedule schedule)
        {
            // BSON dates have millisecond precision. Never make the first claim early.
            var due = schedule.DueAt.ToUnixTimeMilliseconds();
            if (schedule.DueAt.Ticks % TimeSpan.TicksPerMillisecond != 0)
            {
                due++;
            }
            var date = new BsonDateTime(DateTimeOffset.FromUnixTimeMilliseconds(due).UtcDateTime);
            return new BsonDocument
            {
                ["_id"] = Key(Owner, schedule.Id),
                ["parentId"] = _receipt["_id"]["id"],
                ["parentReservationId"] = _receipt["reservationId"],
                ["payload"] = schedule.Payload,
                ["nextIndex"] = 0,
                ["dueAt"] = date,
                ["availableAt"] = date
            };
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_borrowed)
            {
                return;
            }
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
