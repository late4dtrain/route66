using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Data.Tables;

namespace Late4dTrain.Route66.Sagas.AzureTableStorage;

// Keeps saga records in one Azure table, one entity per saga, so the state and the unsent messages are written together:
// the saga name is the partition key and the saga key the row key, both escaped because Azure doesn't allow / \ # ? in
// keys. The entity's ETag is the version, so Azure itself rejects stale updates.
public class AzureTableSagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery, ISagaMaintenanceQuery, ISagaWorkQuery, ISagaPageQuery
{
    // Azure Table Storage stores a string property in at most 64 KiB of UTF-16. The state and the unsent messages are
    // separate properties, so each has this limit.
    public const int MaxStateLength = 32 * 1024;

    private const int Conflict = 409;
    private const int NotFound = 404;
    private const int PreconditionFailed = 412;

    private const string StateProperty = "State";
    private const string UnsentMessagesProperty = "UnsentMessages";
    private const string HandledMessageIdsProperty = "HandledMessageIds";

    private readonly TableClient _table;

    public AzureTableSagaStateStore(AzureTableSagaStoreOptions options)
    {
        var settings = options.Snapshot("Sagas:Store");
        try
        {
            _table = settings.Endpoint is null
                ? new TableClient(settings.ConnectionString, settings.TableName)
                : new TableClient(settings.Endpoint, settings.TableName, settings.Credential);
        }
        catch (Exception error) when (error is ArgumentException or FormatException)
        {
            throw new ArgumentException(settings.Endpoint is null
                ? "Invalid Sagas:Store:ConnectionString."
                : "Invalid Sagas:Store:Endpoint.");
        }
    }

    // Creates the table if it doesn't exist yet.
    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await _table.CreateIfNotExistsAsync(cancellationToken);
    }

    public async Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        var saga = await _table.GetEntityIfExistsAsync<TableEntity>(Escape(sagaName), Escape(sagaKey), cancellationToken: cancellationToken);

        return saga.HasValue && saga.Value is { } entity
            ? new StoredSagaState(entity.GetString(StateProperty), entity.GetString(UnsentMessagesProperty), entity.GetString(HandledMessageIdsProperty), entity.ETag.ToString(),
                entity.GetInt64("MaintenanceTicks") is { } ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null)
            : null;
    }

    public async Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _table.AddEntityAsync(Entity(sagaName, sagaKey, record), cancellationToken);
            return response.Headers.ETag.ToString()!;
        }
        catch (RequestFailedException exception) when (exception.Status == Conflict)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    // The Table service treats a wildcard as an unconditional write. A saga change
    // always requires a concrete version from the record that was read.
    private static ETag ExpectedVersion(string sagaName, string sagaKey, string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Trim() == "*")
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
        return new ETag(version);
    }

    public async Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _table.UpdateEntityAsync(Entity(sagaName, sagaKey, record), ExpectedVersion(sagaName, sagaKey, version), TableUpdateMode.Replace, cancellationToken);
            return response.Headers.ETag.ToString()!;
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
            response = await _table.DeleteEntityAsync(Escape(sagaName), Escape(sagaKey), ExpectedVersion(sagaName, sagaKey, version), cancellationToken);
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

    // Scans every partition, using the entities' last-modified Timestamp. HasUnsentMessages is a separate flag because the
    // table service can't filter on whether a property is set.
    public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default)
    {
        return FindPendingAsync(null, changedBefore, maxCount, cancellationToken);
    }

    Task<IReadOnlyList<SagaIdentity>> ISagaOutboxQuery.FindWithUnsentMessagesAsync(
        IReadOnlyCollection<string> sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        return FindPendingAsync(new HashSet<string>(sagaNames, StringComparer.Ordinal), changedBefore, maxCount, cancellationToken);
    }

    async Task<IReadOnlyList<string>> ISagaPendingDeliveryQuery.FindPendingKeysAsync(
        string sagaName, string receiptId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Table Storage cannot inspect the JSON. Project just the key and batch,
        // and consume every continuation before returning the candidate list.
        var query = _table.QueryAsync<PendingBatch>(
            TableClient.CreateQueryFilter($"PartitionKey eq {Escape(sagaName)} and HasUnsentMessages eq {true}"),
            select: new[] { "RowKey", UnsentMessagesProperty },
            cancellationToken: cancellationToken);
        var keys = new List<string>();
        await foreach (var entity in query)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PendingDeliveryFilter.MayMatch(entity.UnsentMessages, receiptId))
            {
                keys.Add(Uri.UnescapeDataString(entity.RowKey));
            }
        }

        return keys;
    }

    private sealed class PendingBatch : ITableEntity
    {
        public string PartitionKey { get; set; } = string.Empty;
        public string RowKey { get; set; } = string.Empty;
        public DateTimeOffset? Timestamp { get; set; }
        public ETag ETag { get; set; }
        public string? UnsentMessages { get; set; }
    }

    async Task<IReadOnlyList<SagaWorkRow>> ISagaWorkQuery.ReadWorkAsync(string sagaName, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (limit < 1) return Array.Empty<SagaWorkRow>();
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {Escape(sagaName)} and (HasUnsentMessages eq {true} or MaintenanceTicks ge {0L})");
        var fields = new[] { "Timestamp", "HasUnsentMessages", HandledMessageIdsProperty };
        var rows = new List<SagaWorkRow>();
        await foreach (var row in _table.QueryAsync<TableEntity>(filter, Math.Min(limit, 1000), fields, token))
        {
            rows.Add(new SagaWorkRow(row.GetString(HandledMessageIdsProperty),
                row.GetBoolean("HasUnsentMessages") == true
                    ? row.Timestamp ?? throw new InvalidOperationException("Missing saga timestamp.") : null));
            if (rows.Count == limit) break;
        }
        return rows;
    }

    async Task<SagaKeyPage> ISagaPageQuery.ReadPageAsync(string sagaName, SagaPageKind kind, DateTimeOffset cutoff,
        string? afterKey, string? continuation, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Escape(sagaName)}");
        filter += kind switch
        {
            SagaPageKind.Pending when cutoff == DateTimeOffset.MaxValue =>
                TableClient.CreateQueryFilter($" and HasUnsentMessages eq {true}"),
            SagaPageKind.Pending =>
                TableClient.CreateQueryFilter($" and HasUnsentMessages eq {true} and Timestamp lt {cutoff}"),
            SagaPageKind.Maintenance => TableClient.CreateQueryFilter($" and MaintenanceTicks le {cutoff.UtcDateTime.Ticks}"),
            SagaPageKind.Timers =>
                TableClient.CreateQueryFilter($" and (HasUnsentMessages eq {true} or MaintenanceTicks ge {0L})"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (afterKey is not null) filter += TableClient.CreateQueryFilter($" and RowKey gt {Escape(afterKey)}");

        // A filtered partition can return no rows and a continuation. Do not follow it in this call.
        var size = Math.Min(limit, 1000);
        var query = _table.QueryAsync<TableEntity>(filter, size, new[] { "RowKey", "Timestamp" }, token);
        await foreach (var page in query.AsPages(continuation, size))
        {
            var items = new List<SagaCandidate>();
            foreach (var row in page.Values)
            {
                var key = Uri.UnescapeDataString(row.RowKey);
                // Only an exact round trip can be used for point lookup and the next RowKey seek.
                // A page of aliases still advances via the service continuation below.
                if (Escape(key) == row.RowKey)
                    items.Add(new SagaCandidate(key, row.ETag.ToString()));
            }
            return new SagaKeyPage(items, page.ContinuationToken is not null,
                items.Count == 0 ? page.ContinuationToken : null);
        }
        return new SagaKeyPage(Array.Empty<SagaCandidate>(), false);
    }

    async Task<IReadOnlyList<string>> ISagaMaintenanceQuery.FindMaintenanceKeysAsync(
        string sagaName, DateTimeOffset? dueBy, string? afterKey, int maxCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxCount <= 0)
        {
            return Array.Empty<string>();
        }

        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {Escape(sagaName)}");
        filter += dueBy.HasValue
            ? TableClient.CreateQueryFilter($" and MaintenanceTicks le {dueBy.Value.UtcDateTime.Ticks}")
            : TableClient.CreateQueryFilter($" and HasUnsentMessages eq {true}");
        if (afterKey is not null)
        {
            filter += TableClient.CreateQueryFilter($" and RowKey gt {Escape(afterKey)}");
        }
        var keys = new List<string>();
        await foreach (var row in _table.QueryAsync<TableEntity>(filter, Math.Min(maxCount, 1000), new[] { "RowKey" }, cancellationToken))
        {
            keys.Add(Uri.UnescapeDataString(row.RowKey));
            if (keys.Count == maxCount)
            {
                break;
            }
        }
        return keys;
    }

    private async Task<IReadOnlyList<SagaIdentity>> FindPendingAsync(
        HashSet<string>? sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        if (sagaNames is not null && (sagaNames.Count == 0 || maxCount <= 0))
        {
            return Array.Empty<SagaIdentity>();
        }

        var sagas = new List<SagaIdentity>();
        var query = _table.QueryAsync<TableEntity>(
            TableClient.CreateQueryFilter($"HasUnsentMessages eq {true} and Timestamp lt {changedBefore}"),
            select: new[] { "PartitionKey", "RowKey" },
            cancellationToken: cancellationToken);

        await foreach (var entity in query)
        {
            // Filtering the stream avoids the service's limit on comparisons in a single query.
            var sagaName = Uri.UnescapeDataString(entity.PartitionKey);
            if (sagaNames is not null && !sagaNames.Contains(sagaName))
            {
                continue;
            }

            sagas.Add(new SagaIdentity(sagaName, Uri.UnescapeDataString(entity.RowKey)));
            if (sagas.Count == maxCount)
            {
                break;
            }
        }

        return sagas;
    }

    private static TableEntity Entity(string sagaName, string sagaKey, SagaRecord record)
    {
        EnsureFits(sagaName, "Its state", record.State);
        EnsureFits(sagaName, "Its unsent messages", record.UnsentMessages);
        EnsureFits(sagaName, "Its handled message IDs", record.HandledMessageIds);

        var entity = new TableEntity(Escape(sagaName), Escape(sagaKey)) { ["HasUnsentMessages"] = record.UnsentMessages is not null };
        if (record.MaintenanceAt is { } due)
        {
            entity["MaintenanceTicks"] = due.UtcDateTime.Ticks;
        }
        if (record.State is not null)
        {
            entity[StateProperty] = record.State;
        }

        if (record.UnsentMessages is not null)
        {
            entity[UnsentMessagesProperty] = record.UnsentMessages;
        }

        if (record.HandledMessageIds is not null)
        {
            entity[HandledMessageIdsProperty] = record.HandledMessageIds;
        }

        return entity;
    }

    private static void EnsureFits(string sagaName, string what, string? json)
    {
        if (json is not null && json.Length > MaxStateLength)
        {
            throw new InvalidOperationException($"The {sagaName} saga can't be stored in Azure Table Storage. {what}: {json.Length} characters, but one property holds at most {MaxStateLength}.");
        }
    }

    private static string Escape(string key)
    {
        return Uri.EscapeDataString(key);
    }
}
