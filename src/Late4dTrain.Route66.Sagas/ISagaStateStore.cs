using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Where sagas keep their state, as JSON. Every change is conditional: Insert fails if the saga already exists, and Update
// and Delete fail unless the saga still exists at the version Find returned. The failure is a SagaConflictException, after
// which the message is handled again on the stored state, so two messages for the same saga can't overwrite each other.
// A store may reformat the JSON, as long as it reads back the same values.
public interface ISagaStateStore
{
    // Null when no saga with that name and key is stored.
    Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default);

    Task InsertAsync(string sagaName, string sagaKey, string state, CancellationToken cancellationToken = default);

    Task UpdateAsync(string sagaName, string sagaKey, string state, string version, CancellationToken cancellationToken = default);

    Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default);
}
