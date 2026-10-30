using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;

namespace Late4dTrain.Route66.Sagas.AzureTableStorage;

// Keeps saga state in one Azure table: the saga name is the partition key and the saga key the row key, both escaped
// because Azure doesn't allow / \ # ? in keys. The entity's ETag is the version, so Azure itself rejects stale updates.
public class AzureTableSagaStateStore : ISagaStateStore
{
    // Azure Table Storage stores a string property in at most 64 KiB of UTF-16.
    public const int MaxStateLength = 32 * 1024;

    private const int Conflict = 409;
    private const int NotFound = 404;
    private const int PreconditionFailed = 412;

    private readonly TableClient _table;

    public AzureTableSagaStateStore(AzureTableSagaStoreOptions options)
    {
        _table = new TableClient(options.ConnectionString, options.TableName);
    }

    // Creates the table if it doesn't exist yet.
    public Task CreateTableIfNotExistsAsync(CancellationToken cancellationToken = default)
    {
        return _table.CreateIfNotExistsAsync(cancellationToken);
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        var saga = await _table.GetEntityIfExistsAsync<TableEntity>(Escape(sagaName), Escape(sagaKey), cancellationToken: cancellationToken);

        return saga.HasValue && saga.Value is { } entity
            ? new StoredSagaState(entity.GetString("State"), entity.ETag.ToString())
            : null;
    }

    public async Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default)
    {
        try
        {
            await _table.AddEntityAsync(Entity(sagaName, sagaKey, state), cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == Conflict)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public async Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
    {
        try
        {
            await _table.UpdateEntityAsync(Entity(sagaName, sagaKey, state), new ETag(version), TableUpdateMode.Replace, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is PreconditionFailed or NotFound)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    public async Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        Response response;
        try
        {
            response = await _table.DeleteEntityAsync(Escape(sagaName), Escape(sagaKey), new ETag(version), cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == PreconditionFailed)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        // The client treats deleting a missing entity as success, but here it means another message deleted it first.
        if (response.Status == NotFound)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    private static TableEntity Entity(string sagaName, string sagaKey, string state)
    {
        if (state.Length > MaxStateLength)
        {
            throw new InvalidOperationException($"The {sagaName} saga's state is {state.Length} characters; Azure Table Storage holds at most {MaxStateLength}.");
        }

        return new TableEntity(Escape(sagaName), Escape(sagaKey)) { ["State"] = state };
    }

    private static string Escape(string key)
    {
        return Uri.EscapeDataString(key);
    }
}
