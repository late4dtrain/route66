using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Recovery.MongoDb;

/// <summary>One document per delivery. All transitions compare the current revision in the same write.</summary>
public sealed class MongoDbRecoveryStore : IRecoveryStore, IRecoveryWorkQuery, IRecoveryEndpointQuery
{
    private static readonly FilterDefinitionBuilder<BsonDocument> Filter = Builders<BsonDocument>.Filter;
    // MongoDB otherwise matches scalar predicates against elements of a BSON array.
    private static FilterDefinition<BsonDocument> Scalar(string field, BsonType type) =>
        Filter.Type(field, type) & Filter.Not(Filter.Type(field, BsonType.Array));
    private static readonly FilterDefinition<BsonDocument> Valid =
        Scalar("_id", BsonType.Binary) & Scalar("owner", BsonType.String) & Scalar("key", BsonType.String)
        & Scalar("endpoint", BsonType.String) & Scalar("revision", BsonType.String) & Scalar("status", BsonType.Int32)
        & Scalar("available", BsonType.Int64) & Scalar("document", BsonType.String);
    private readonly IMongoCollection<BsonDocument> _rows;

    public MongoDbRecoveryStore(IMongoDatabase database, string collectionName = "route66_recovery")
    {
        if (database is null) throw new ArgumentNullException(nameof(database));
        if (string.IsNullOrWhiteSpace(collectionName) || collectionName.Contains('$') || collectionName.Any(char.IsControl))
            throw new ArgumentException("Supply a valid collection name.", nameof(collectionName));
        _rows = database.GetCollection<BsonDocument>(collectionName)
            .WithReadConcern(ReadConcern.Majority).WithWriteConcern(WriteConcern.WMajority)
            .WithReadPreference(ReadPreference.Primary);
    }

    public bool IsDurable => true;

    public async Task InitializeAsync(CancellationToken token)
    {
        var keys = Builders<BsonDocument>.IndexKeys;
        await _rows.Indexes.CreateManyAsync(new[]
        {
            new CreateIndexModel<BsonDocument>(keys.Ascending("owner").Ascending("status").Ascending("available").Ascending("key"),
                new CreateIndexOptions { Name = "recovery_due", Collation = Collation.Simple }),
            // An inconsistent binary _id must not introduce a second position with the same logical key.
            new CreateIndexModel<BsonDocument>(keys.Ascending("owner").Ascending("key"),
                new CreateIndexOptions { Name = "recovery_page", Collation = Collation.Simple, Unique = true }),
            new CreateIndexModel<BsonDocument>(keys.Ascending("owner").Ascending("endpoint").Ascending("status").Ascending("key"),
                new CreateIndexOptions { Name = "recovery_scope", Collation = Collation.Simple })
        }, cancellationToken: token);
    }

    // Use a binary ID so the primary key is exact even under a linguistic collection collation.
    private static BsonBinaryData Id(string owner, string key) =>
        new(System.Text.Encoding.UTF8.GetBytes(owner.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + owner + key));

    private static RecoveryRow Read(BsonDocument row) => new(row["owner"].AsString, row["key"].AsString,
        row["revision"].AsString, (RecoveryStatus)row["status"].AsInt32, row["available"].AsInt64, row["document"].AsString,
        row["endpoint"].AsString);

    private static FilterDefinition<BsonDocument> Identity(string owner, string key) =>
        Valid & Filter.Eq("_id", Id(owner, key)) & Filter.Eq("owner", owner) & Filter.Eq("key", key);

    public async Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token)
    {
        var row = await _rows.Find(Filter.Eq("_id", Id(owner, key))).FirstOrDefaultAsync(token);
        if (row is null) return null;
        if (!row.TryGetValue("owner", out var storedOwner) || !storedOwner.Equals((BsonValue)owner) ||
            !row.TryGetValue("key", out var storedKey) || !storedKey.Equals((BsonValue)key))
            throw new InvalidOperationException("The recovery index does not match the stored identity.");
        return Read(row);
    }

    public async Task<RecoveryRow?> FindEndpointAsync(string owner, string endpointId, string key, string? quarantineRevision,
        CancellationToken token)
    {
        var filter = Identity(owner, key) & Filter.Eq("endpoint", endpointId);
        if (quarantineRevision is not null)
            filter &= Filter.Eq("status", (int)RecoveryStatus.Quarantined) & Filter.Eq("revision", quarantineRevision);
        var row = await _rows.Find(filter, new FindOptions { Collation = Collation.Simple }).FirstOrDefaultAsync(token);
        return row is null ? null : Read(row);
    }

    public async Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? leaseCutoff, CancellationToken token)
    {
        var document = new BsonDocument
        {
            ["_id"] = Id(row.Owner, row.Key),
            ["owner"] = row.Owner,
            ["endpoint"] = row.EndpointId,
            ["key"] = row.Key,
            ["revision"] = row.Revision,
            ["status"] = (int)row.Status,
            ["available"] = row.AvailableAt,
            ["document"] = row.Document
        };
        if (expectedRevision is null)
        {
            if (leaseCutoff.HasValue) return false;
            try
            {
                await _rows.InsertOneAsync(document, cancellationToken: token);
                return true;
            }
            catch (MongoWriteException failure) when (failure.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                if (await FindAsync(row.Owner, row.Key, token) is null) throw;
                return false;
            }
        }

        var filter = Identity(row.Owner, row.Key) & Filter.Eq("revision", expectedRevision)
            & (Filter.Eq("endpoint", row.EndpointId) | Filter.Eq("endpoint", string.Empty));
        if (leaseCutoff.HasValue)
            filter &= Filter.Eq("status", (int)RecoveryStatus.Leased) & Filter.Gt("available", leaseCutoff.Value);
        var result = await _rows.ReplaceOneAsync(filter, document, new ReplaceOptions { Collation = Collation.Simple }, token);
        return result.MatchedCount == 1;
    }

    public async Task<IReadOnlyList<RecoveryWorkGroup>> ReadWorkAsync(string owner, long now, CancellationToken token)
    {
        // ScanAsync excludes inconsistent binary IDs. A server-side group over the indexed fields
        // alone would count another owner's work after damage to the owner or key field.
        var active = Filter.In("status", new[] { (int)RecoveryStatus.Leased, (int)RecoveryStatus.Quarantined });
        var timed = Filter.In("status", new[] { (int)RecoveryStatus.Pending, (int)RecoveryStatus.Completed });
        var filter = Valid & Filter.Eq("owner", owner) & (active | (timed & Filter.Lte("available", now)));
        using var cursor = await _rows.Find(filter, new FindOptions { Collation = Collation.Simple, BatchSize = 256 })
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("key").Include("status").Include("available"))
            .ToCursorAsync(token);
        var groups = new Dictionary<(RecoveryStatus Status, bool Ready), (long Count, long First)>();
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var row in cursor.Current)
            {
                var key = row["key"].AsString;
                if (key.Length == 0 || !row["_id"].Equals(Id(owner, key))) continue;
                var available = row["available"].AsInt64;
                var group = ((RecoveryStatus)row["status"].AsInt32, available <= now);
                groups[group] = groups.TryGetValue(group, out var prior)
                    ? (prior.Count + 1, Math.Min(prior.First, available)) : (1L, available);
            }
        }
        return groups.Select(pair => new RecoveryWorkGroup(pair.Key.Status, pair.Key.Ready,
            pair.Value.Count, pair.Value.First)).ToArray();
    }

    public async Task<IReadOnlyList<RecoveryIndex>> ScanQuarantinedAsync(string owner, string endpointId, string? after,
        int limit, CancellationToken token)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var filter = Valid & Filter.Eq("owner", owner) & Filter.Eq("endpoint", endpointId)
            & Filter.Eq("status", (int)RecoveryStatus.Quarantined) & Filter.Gt("key", after ?? "")
            & Filter.Regex("key", new BsonRegularExpression(@"\A[0-9A-F]{64}\z"));
        var rows = await _rows.Find(filter, new FindOptions { Collation = Collation.Simple })
            .Sort(Builders<BsonDocument>.Sort.Ascending("key")).Limit(limit)
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("key").Include("revision")
                .Include("available").Include("endpoint")).ToListAsync(token);
        return rows.Select(row =>
        {
            var key = row["key"].AsString;
            // Keep the physical position of an inconsistent index entry so later pages
            // still advance. An empty revision cannot authorise a payload lookup.
            var revision = row["_id"].Equals(Id(owner, key)) ? row["revision"].AsString : string.Empty;
            return new RecoveryIndex(owner, key, revision, RecoveryStatus.Quarantined, row["available"].AsInt64,
                row["endpoint"].AsString);
        }).ToArray();
    }

    public async Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after,
        int limit, CancellationToken token)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var filter = Valid & Filter.Eq("owner", owner) & Filter.Gt("key", after ?? "");
        var sort = Builders<BsonDocument>.Sort;
        if (scan != RecoveryScan.All)
        {
            filter &= Filter.Lte("available", now) & (scan == RecoveryScan.Expired
                ? Filter.Eq("status", (int)RecoveryStatus.Completed)
                : Filter.In("status", new[] { (int)RecoveryStatus.Pending, (int)RecoveryStatus.Leased }));
        }

        // Count only consistent IDs toward the page. A damaged first entry must not block
        // subsequent claims or cause cleanup to address a different record.
        using var cursor = await _rows.Find(filter, new FindOptions { Collation = Collation.Simple, BatchSize = limit })
            .Sort(scan == RecoveryScan.All ? sort.Ascending("key") : sort.Ascending("available").Ascending("key"))
            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("key").Include("status")
                .Include("revision").Include("available").Include("endpoint")).ToCursorAsync(token);
        var page = new List<RecoveryIndex>();
        while (await cursor.MoveNextAsync(token))
        {
            foreach (var row in cursor.Current)
            {
                var key = row["key"].AsString;
                if (!row["_id"].Equals(Id(owner, key))) continue;
                page.Add(new RecoveryIndex(owner, key, row["revision"].AsString,
                    (RecoveryStatus)row["status"].AsInt32, row["available"].AsInt64, row["endpoint"].AsString));
                if (page.Count == limit) return page;
            }
        }
        return page;
    }

    public async Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token)
    {
        var filter = Identity(owner, key) & Filter.Eq("revision", revision)
            & Filter.Eq("status", (int)RecoveryStatus.Completed) & Filter.Lte("available", now);
        var result = await _rows.DeleteOneAsync(filter, new DeleteOptions { Collation = Collation.Simple }, token);
        return result.DeletedCount == 1;
    }
}
