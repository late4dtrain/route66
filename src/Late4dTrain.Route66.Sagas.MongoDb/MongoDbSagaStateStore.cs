using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Sagas.MongoDb;

// Keeps saga state in one MongoDB collection, one document per saga. The document's _id is the saga's name and key, so
// MongoDB itself keeps them unique and no index needs creating. The state is kept as the JSON text, so no value changes
// on the way through BSON; every update and delete checks a version counter.
public class MongoDbSagaStateStore : ISagaStateStore, IDisposable
{
    private readonly MongoClient _client;
    private readonly IMongoCollection<BsonDocument> _sagas;

    public MongoDbSagaStateStore(MongoDbSagaStoreOptions options)
    {
        _client = new MongoClient(options.ConnectionString);
        _sagas = _client.GetDatabase(options.DatabaseName).GetCollection<BsonDocument>(options.CollectionName);
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        var saga = await _sagas.Find(ById(sagaName, sagaKey)).FirstOrDefaultAsync(cancellationToken);

        return saga is null
            ? null
            : new StoredSagaState(saga["state"].AsString, saga["version"].ToInt64().ToString(CultureInfo.InvariantCulture));
    }

    public async Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var saga = new BsonDocument
        {
            ["_id"] = Id(sagaName, sagaKey),
            ["state"] = state,
            ["version"] = 1L,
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
    }

    public async Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
    {
        var update = Builders<BsonDocument>.Update
            .Set("state", state)
            .Inc("version", 1L)
            .Set("updatedAt", DateTime.UtcNow);
        var result = await _sagas.UpdateOneAsync(ByIdAndVersion(sagaName, sagaKey, version), update, cancellationToken: cancellationToken);

        if (result.MatchedCount == 0)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        var result = await _sagas.DeleteOneAsync(ByIdAndVersion(sagaName, sagaKey, version), cancellationToken);

        if (result.DeletedCount == 0)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    // Field order matters when MongoDB compares embedded documents, so the id is always built the same way.
    private static BsonDocument Id(string sagaName, string sagaKey)
    {
        return new BsonDocument { ["sagaName"] = sagaName, ["sagaKey"] = sagaKey };
    }

    private static FilterDefinition<BsonDocument> ById(string sagaName, string sagaKey)
    {
        return Builders<BsonDocument>.Filter.Eq("_id", Id(sagaName, sagaKey));
    }

    // A version this store didn't hand out can't match any document.
    private static FilterDefinition<BsonDocument> ByIdAndVersion(string sagaName, string sagaKey, string version)
    {
        if (!long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return ById(sagaName, sagaKey) & Builders<BsonDocument>.Filter.Eq("version", number);
    }
}
