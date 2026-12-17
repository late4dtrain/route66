using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Keeps saga records in memory, for tests and local development: they are lost when the application stops and aren't
// shared between instances of it.
public class InMemorySagaStateStore : ISagaStateStore, ISagaStoreSchema, ISagaOutboxQuery, ISagaPendingDeliveryQuery, ISagaMaintenanceQuery, ISagaWorkQuery
{
    private readonly Dictionary<(string SagaName, string SagaKey), (SagaRecord Record, long Version, DateTimeOffset ChangedAt)> _sagas = new();
    // Allocate under the dictionary lock, across keys, so deleting a saga never resets its version.
    private long _lastVersion;
    private readonly TimeProvider _clock;

    public InMemorySagaStateStore() : this(TimeProvider.System) { }

    // The resender and its read-only probe compare this timestamp with the host's clock.
    public InMemorySagaStateStore(TimeProvider clock) =>
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    // There is nothing to create in memory.
    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            return Task.FromResult(_sagas.TryGetValue((sagaName, sagaKey), out var saga)
                ? new StoredSagaState(saga.Record.State, saga.Record.UnsentMessages, saga.Record.HandledMessageIds, VersionText(saga.Version), saga.Record.MaintenanceAt)
                : null);
        }
    }

    public Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            if (_sagas.ContainsKey((sagaName, sagaKey)))
            {
                throw new SagaConflictException(sagaName, sagaKey);
            }

            var version = checked(++_lastVersion);
            _sagas[(sagaName, sagaKey)] = (record, version, _clock.GetUtcNow());
            return Task.FromResult(VersionText(version));
        }
    }

    public Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            EnsureVersion(sagaName, sagaKey, version);
            var newVersion = checked(++_lastVersion);
            _sagas[(sagaName, sagaKey)] = (record, newVersion, _clock.GetUtcNow());
            return Task.FromResult(VersionText(newVersion));
        }
    }

    public Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            EnsureVersion(sagaName, sagaKey, version);
            _sagas.Remove((sagaName, sagaKey));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return FindPendingAsync(null, changedBefore, maxCount);
    }

    Task<IReadOnlyList<SagaIdentity>> ISagaOutboxQuery.FindWithUnsentMessagesAsync(
        IReadOnlyCollection<string> sagaNames, DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return FindPendingAsync(new HashSet<string>(sagaNames, StringComparer.Ordinal), changedBefore, maxCount);
    }

    Task<IReadOnlyList<string>> ISagaPendingDeliveryQuery.FindPendingKeysAsync(
        string sagaName, string receiptId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keys = new List<string>();
        lock (_sagas)
        {
            foreach (var saga in _sagas)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (saga.Key.SagaName == sagaName && PendingDeliveryFilter.MayMatch(saga.Value.Record.UnsentMessages, receiptId))
                {
                    keys.Add(saga.Key.SagaKey);
                }
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(keys);
    }

    Task<IReadOnlyList<SagaWorkRow>> ISagaWorkQuery.ReadWorkAsync(string sagaName, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            var rows = new List<SagaWorkRow>();
            foreach (var pair in _sagas)
            {
                token.ThrowIfCancellationRequested();
                if (rows.Count >= limit) break;
                var record = pair.Value.Record;
                if (pair.Key.SagaName != sagaName || record.UnsentMessages is null && !record.MaintenanceAt.HasValue)
                    continue;
                rows.Add(new SagaWorkRow(record.HandledMessageIds,
                    record.UnsentMessages is null ? null : pair.Value.ChangedAt));
            }
            return Task.FromResult<IReadOnlyList<SagaWorkRow>>(rows);
        }
    }

    Task<IReadOnlyList<string>> ISagaMaintenanceQuery.FindMaintenanceKeysAsync(
        string sagaName, DateTimeOffset? dueBy, string? afterKey, int maxCount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sagas)
        {
            var keys = _sagas.Where(item => item.Key.SagaName == sagaName &&
                    string.CompareOrdinal(item.Key.SagaKey, afterKey) > 0 &&
                    (dueBy is null ? item.Value.Record.UnsentMessages is not null : item.Value.Record.MaintenanceAt <= dueBy))
                .Select(item => item.Key.SagaKey).OrderBy(key => key, StringComparer.Ordinal).Take(maxCount).ToList();
            return Task.FromResult<IReadOnlyList<string>>(keys);
        }
    }

    private Task<IReadOnlyList<SagaIdentity>> FindPendingAsync(HashSet<string>? sagaNames, DateTimeOffset changedBefore, int maxCount)
    {
        if (sagaNames is { Count: 0 })
        {
            return Task.FromResult<IReadOnlyList<SagaIdentity>>(Array.Empty<SagaIdentity>());
        }

        lock (_sagas)
        {
            IReadOnlyList<SagaIdentity> sagas = _sagas
                .Where(saga => saga.Value.Record.UnsentMessages is not null && saga.Value.ChangedAt < changedBefore)
                .Where(saga => sagaNames is null || sagaNames.Contains(saga.Key.SagaName))
                .OrderBy(saga => saga.Value.ChangedAt)
                .Take(maxCount)
                .Select(saga => new SagaIdentity(saga.Key.SagaName, saga.Key.SagaKey))
                .ToList();

            return Task.FromResult(sagas);
        }
    }

    // Throws unless the saga is stored at exactly that version. Called inside the lock.
    private void EnsureVersion(string sagaName, string sagaKey, string version)
    {
        if (!_sagas.TryGetValue((sagaName, sagaKey), out var saga) || VersionText(saga.Version) != version)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }
    }

    private static string VersionText(long version)
    {
        return version.ToString(CultureInfo.InvariantCulture);
    }
}
