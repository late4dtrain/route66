using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Keeps saga state in memory, for tests and local development: it is lost when the application stops and isn't shared
// between instances of it.
public class InMemorySagaStateStore : ISagaStateStore
{
    private readonly Dictionary<(string SagaName, string SagaKey), (string State, long Version)> _sagas = new();

    public Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default)
    {
        lock (_sagas)
        {
            return Task.FromResult(_sagas.TryGetValue((sagaName, sagaKey), out var saga)
                ? new StoredSagaState(saga.State, saga.Version.ToString(CultureInfo.InvariantCulture))
                : null);
        }
    }

    public Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default)
    {
        lock (_sagas)
        {
            if (_sagas.ContainsKey((sagaName, sagaKey)))
            {
                throw new SagaConflictException(sagaName, sagaKey);
            }

            _sagas[(sagaName, sagaKey)] = (state, 1);
        }

        return Task.CompletedTask;
    }

    public Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default)
    {
        lock (_sagas)
        {
            var storedVersion = StoredVersion(sagaName, sagaKey, version);
            _sagas[(sagaName, sagaKey)] = (state, storedVersion + 1);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default)
    {
        lock (_sagas)
        {
            StoredVersion(sagaName, sagaKey, version);
            _sagas.Remove((sagaName, sagaKey));
        }

        return Task.CompletedTask;
    }

    // Throws unless the saga is stored at exactly that version. Called inside the lock.
    private long StoredVersion(string sagaName, string sagaKey, string version)
    {
        if (!_sagas.TryGetValue((sagaName, sagaKey), out var saga) || saga.Version.ToString(CultureInfo.InvariantCulture) != version)
        {
            throw new SagaConflictException(sagaName, sagaKey);
        }

        return saga.Version;
    }
}
