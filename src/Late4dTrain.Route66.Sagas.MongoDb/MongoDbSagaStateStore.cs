using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Sagas.MongoDb;

// Keeps saga records in one MongoDB collection, one document per saga, so the state, the unsent messages and the handled
// message IDs are written together. The document's _id is the saga's name and key, so MongoDB itself keeps them unique. Both are kept as JSON text,
// so no value changes on the way through BSON; every update and delete checks a version counter.
public class MongoDbSagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery, ISagaMaintenanceQuery, ISagaWorkQuery, ISagaPageQuery, IDisposable
{
    // MongoDB's error code when a collection that already exists is created.
    private const int NamespaceExists = 48;

    private readonly MongoClient? _ownedClient;
    private readonly IMongoDatabase _database;
    private readonly string _collectionName;
    private readonly IMongoCollection<BsonDocument> _sagas;

    public MongoDbSagaStateStore(MongoDbSagaStoreOptions options, IMongoDatabase? database = null)
    {
        var settings = options.Snapshot(database?.DatabaseNamespace.DatabaseName, "Sagas:Store");
        _collectionName = settings.CollectionName;
        try
        {
            if (database is null)
            {
                _ownedClient = new MongoClient(settings.ConnectionString);
                database = _ownedClient.GetDatabase(settings.DatabaseName);
            }

            // State and ownership checks must observe the primary. Preserve the caller's
            // read and write concerns, but never report an unconfirmed insert as a save.
            _database = database.WithReadPreference(ReadPreference.Primary);
            _sagas = _database.GetCollection<BsonDocument>(_collectionName);
            if (!_sagas.Settings.WriteConcern.IsAcknowledged)
            {
                throw new InvalidOperationException("The MongoDB saga store requires acknowledged writes.");
            }
        }
        catch
        {
            _ownedClient?.Dispose();
            throw;
        }
    }

    // Creates the collection if it doesn't exist, and the partial index on updatedAt that keeps the resender's search for
    // unsent messages cheap: it only holds the rare documents with something to send.
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _database.CreateCollectionAsync(_collectionName, cancellationToken: cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.Code == NamespaceExists)
        {
        }

        var unsentIndex = new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("updatedAt"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "unsent",
                PartialFilterExpression = HasUnsentMessages
            });
        await _sagas.Indexes.CreateOneAsync(unsentIndex, cancellationToken: cancellationToken);
        var dueIndex = new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("_id.sagaName").Ascending("maintenanceTicks"),
            new CreateIndexOptions<BsonDocument>
            {
                Name = "due",
                PartialFilterExpression = Builders<BsonDocument>.Filter.Type("maintenanceTicks", BsonType.Int64)
            });
        await _sagas.Indexes.CreateOneAsync(dueIndex, cancellationToken: cancellationToken);
        var pageIndex = new CreateIndexModel<BsonDocument>(
            Builders<BsonDocument>.IndexKeys.Ascending("_id.sagaName").Ascending("_id.sagaKey"),
            new CreateIndexOptions { Name = "saga_keys", Collation = Collation.Simple });
        await _sagas.Indexes.CreateOneAsync(pageIndex, cancellationToken: cancellationToken);
    }

    /// <summary>Read-only deployment check for a collection whose default collation preserves exact string identities.</summary>
    public async Task ValidateKeyComparisonAsync(CancellationToken cancellationToken = default)
    {
        var options = new ListCollectionsOptions { Filter = Builders<BsonDocument>.Filter.Eq("name", _collectionName) };
        using var collections = await _database.ListCollectionsAsync(options, cancellationToken);
        var collection = await collections.FirstOrDefaultAsync(cancellationToken);
        if (collection is null)
        {
            throw new InvalidOperationException("The MongoDB saga collection must exist before checking its collation.");
        }

        if (collection["options"].AsBsonDocument.TryGetValue("collation", out var collation)
            && collation["locale"].AsString != "simple")
        {
            throw new InvalidOperationException("Exact saga keys require a MongoDB collection with simple collation.");
        }
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        var saga = await _sagas.Find(ById(sagaName, sagaKey)).FirstOrDefaultAsync(cancellationToken);

        return saga is null
            ? null
            : new StoredSagaState(
                StringOrNull(saga, "state"),
                StringOrNull(saga, "unsentMessages"),
                StringOrNull(saga, "handledMessageIds"),
                VersionText(saga["version"].ToInt64()),
                saga.TryGetValue("maintenanceTicks", out var due) && due.IsInt64 ? new DateTimeOffset(due.AsInt64, TimeSpan.Zero) : null);
    }

    public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var initialVersion = SagaVersion.NewCounter();
        var saga = new BsonDocument
        {
            ["_id"] = Id(sagaName, sagaKey),
            ["state"] = (BsonValue?)record.State ?? BsonNull.Value,
            ["unsentMessages"] = (BsonValue?)record.UnsentMessages ?? BsonNull.Value,
            ["handledMessageIds"] = (BsonValue?)record.HandledMessageIds ?? BsonNull.Value,
            ["maintenanceTicks"] = record.MaintenanceAt is { } due ? new BsonInt64(due.UtcDateTime.Ticks) : BsonNull.Value,
            ["version"] = initialVersion,
            ["createdAt"] = now,
            ["updatedAt"] = now
        };

        try
        {
            await _sagas.InsertOneAsync(saga, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return VersionText(initialVersion);
    }

    public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
    {
        var expectedVersion = ParseVersion(sagaName, sagaKey, version);
        var update = Builders<BsonDocument>.Update
            .Set("state", (BsonValue?)record.State ?? BsonNull.Value)
            .Set("unsentMessages", (BsonValue?)record.UnsentMessages ?? BsonNull.Value)
            .Set("handledMessageIds", (BsonValue?)record.HandledMessageIds ?? BsonNull.Value)
            .Set("maintenanceTicks", record.MaintenanceAt is { } due ? (BsonValue)new BsonInt64(due.UtcDateTime.Ticks) : BsonNull.Value)
            .Inc("version", 1L)
            .Set("updatedAt", DateTime.UtcNow);
        var result = await _sagas.UpdateOneAsync(ByIdAndVersion(sagaName, sagaKey, expectedVersion), update, cancellationToken: cancellationToken);

        if (result.MatchedCount == 0)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return VersionText(expectedVersion + 1);
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        var result = await _sagas.DeleteOneAsync(ByIdAndVersion(sagaName, sagaKey, ParseVersion(sagaName, sagaKey, version)), cancellationToken);

        if (result.DeletedCount == 0)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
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
        var filter = Builders<BsonDocument>.Filter;
        // A literal search can rule out only a plain, unescaped leading receipt.
        var prefix = new BsonRegularExpression("^" + Regex.Escape(PendingDeliveryFilter.Prefix) + @"[^""\\]*""");
        var receipt = new BsonRegularExpression("^" + Regex.Escape(PendingDeliveryFilter.Prefix + receiptId + "\""));
        var candidates = CanonicalIdentity & HasPendingBatch & filter.Eq("_id.sagaName", sagaName)
            & (filter.Not(filter.Regex("unsentMessages", prefix)) | filter.Regex("unsentMessages", receipt));
        using var rows = await _sagas.Find(candidates, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("updatedAt"))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("unsentMessages"))
            .ToCursorAsync(cancellationToken);

        var keys = new List<string>();
        while (await rows.MoveNextAsync(cancellationToken))
        {
            foreach (var row in rows.Current)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (PendingDeliveryFilter.MayMatch(row["unsentMessages"].AsString, receiptId))
                {
                    keys.Add(row["_id"]["sagaKey"].AsString);
                }
            }
        }

        return keys;
    }

    async Task<IReadOnlyList<SagaWorkRow>> ISagaWorkQuery.ReadWorkAsync(string sagaName, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (limit < 1) return Array.Empty<SagaWorkRow>();
        var filter = Builders<BsonDocument>.Filter;
        var match = filter.Eq("_id.sagaName", sagaName) & CanonicalIdentity &
            (HasPendingBatch | filter.Type("maintenanceTicks", BsonType.Int64));
        var rows = await _sagas.Aggregate(new AggregateOptions { Collation = Collation.Simple }).Match(match)
            .Limit(limit).Project<BsonDocument>(new BsonDocument
            {
                ["_id"] = 0,
                ["handledMessageIds"] = 1,
                ["updatedAt"] = 1,
                ["pending"] = new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$unsentMessages"), "string" })
            }).ToListAsync(token);
        return rows.Select(row => new SagaWorkRow(StringOrNull(row, "handledMessageIds"),
            row["pending"].AsBoolean ? row["updatedAt"].ToUniversalTime() : null)).ToList();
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
        var filter = Builders<BsonDocument>.Filter;
        var hasDeadline = filter.Type("maintenanceTicks", BsonType.Int64);
        var predicate = kind switch
        {
            SagaPageKind.Pending when cutoff == DateTimeOffset.MaxValue => HasPendingBatch,
            SagaPageKind.Pending => UnsentChangedBefore(cutoff),
            SagaPageKind.Maintenance => hasDeadline & filter.Lte("maintenanceTicks", cutoff.UtcDateTime.Ticks),
            SagaPageKind.Timers => HasPendingBatch | hasDeadline,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var query = filter.Eq("_id.sagaName", sagaName) & CanonicalIdentity & ReadableFields & predicate;
        if (afterKey is not null) query &= filter.Gt("_id.sagaKey", afterKey);

        var rows = await _sagas.Find(query, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("_id.sagaKey"))
            .Limit(limit)
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("version"))
            .ToListAsync(token);
        var items = rows.Select(row => new SagaCandidate(row["_id"]["sagaKey"].AsString,
            VersionText(row["version"].AsInt64))).ToList();
        return new SagaKeyPage(items, items.Count == limit);
    }

    private async Task<IReadOnlyList<SagaIdentity>> FindPendingAsync(
        IReadOnlyCollection<string>? sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (sagaNames is not null && (sagaNames.Count == 0 || maxCount <= 0))
        {
            return Array.Empty<SagaIdentity>();
        }

        var filter = UnsentChangedBefore(changedBefore) & CanonicalIdentity;
        if (sagaNames is not null)
        {
            filter &= Builders<BsonDocument>.Filter.In("_id.sagaName", sagaNames);
        }

        var sagas = await _sagas.Find(filter, sagaNames is null ? null : new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("updatedAt"))
            .Limit(maxCount)
            .Project(Builders<BsonDocument>.Projection.Include("_id"))
            .ToListAsync(cancellationToken);

        return sagas.Select(saga => new SagaIdentity(saga["_id"]["sagaName"].AsString, saga["_id"]["sagaKey"].AsString)).ToList();
    }

    public void Dispose()
    {
        _ownedClient?.Dispose();
    }

    // Both the unsent index's partial filter and the resender's query use this one condition: MongoDB only uses a partial
    // index for a query that implies the index's filter, and "not null" doesn't imply "a string".
    internal static FilterDefinition<BsonDocument> HasUnsentMessages { get; } = Builders<BsonDocument>.Filter.Type("unsentMessages", BsonType.String);

    // A BSON array containing a string also passes the partial index's $type filter.
    // Exclude such rows before they can fill the hosted resender's entire page.
    private static FilterDefinition<BsonDocument> HasPendingBatch { get; } = HasUnsentMessages
        & Builders<BsonDocument>.Filter.Not(Builders<BsonDocument>.Filter.Type("unsentMessages", BsonType.Array));

    internal static FilterDefinition<BsonDocument> UnsentChangedBefore(DateTimeOffset changedBefore)
    {
        return HasPendingBatch & Builders<BsonDocument>.Filter.Lt("updatedAt", changedBefore.UtcDateTime);
    }

    // A dotted match can include an array, a missing key, or a distinct embedded
    // document that would alias the same logical key. Apply the point-lookup shape
    // before sorting and limiting, so such records cannot pin a page.
    private static FilterDefinition<BsonDocument> CanonicalIdentity { get; } =
        new BsonDocument("$expr", new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$_id.sagaName"), "string" }),
            new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$_id.sagaKey"), "string" }),
            new BsonDocument("$eq", new BsonArray { "$_id", Id("$_id.sagaName", "$_id.sagaKey") })
        }));

    // A malformed field would otherwise throw during point lookup and prevent an inspector
    // advancing past the row. Aggregation $type tests the field itself, including for arrays.
    private static FilterDefinition<BsonDocument> ReadableFields { get; } =
        new BsonDocument("$expr", new BsonDocument("$and", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$version"), "long" }),
            OptionalString("state"), OptionalString("handledMessageIds"), OptionalString("unsentMessages"),
            new BsonDocument("$or", new BsonArray
            {
                new BsonDocument("$in", new BsonArray { new BsonDocument("$type", "$maintenanceTicks"), new BsonArray { "null", "missing" } }),
                new BsonDocument("$and", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { new BsonDocument("$type", "$maintenanceTicks"), "long" }),
                    new BsonDocument("$gte", new BsonArray { "$maintenanceTicks", 0L }),
                    new BsonDocument("$lte", new BsonArray { "$maintenanceTicks", DateTimeOffset.MaxValue.Ticks })
                })
            })
        }));

    private static BsonDocument OptionalString(string field) =>
        new("$in", new BsonArray { new BsonDocument("$type", "$" + field), new BsonArray { "string", "null", "missing" } });

    // Field order matters when MongoDB compares embedded documents, so the id is always built the same way.
    private static BsonDocument Id(string sagaName, string sagaKey)
    {
        return new BsonDocument { ["sagaName"] = sagaName, ["sagaKey"] = sagaKey };
    }

    private static FilterDefinition<BsonDocument> ById(string sagaName, string sagaKey)
    {
        return Builders<BsonDocument>.Filter.Eq("_id", Id(sagaName, sagaKey));
    }

    private static FilterDefinition<BsonDocument> ByIdAndVersion(string sagaName, string sagaKey, long version)
    {
        return ById(sagaName, sagaKey) & Builders<BsonDocument>.Filter.Eq("version", version);
    }

    // A version this store didn't hand out can't match any document.
    private static long ParseVersion(string sagaName, string sagaKey, string version)
    {
        return long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new SagaConflictException(sagaName, sagaKey);
    }

    private static string? StringOrNull(BsonDocument saga, string field)
    {
        return saga.TryGetValue(field, out var value) && !value.IsBsonNull ? value.AsString : null;
    }

    private static string VersionText(long version)
    {
        return version.ToString(CultureInfo.InvariantCulture);
    }
}
