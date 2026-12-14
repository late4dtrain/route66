using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// Where sagas keep their records: state and unsent messages, as JSON, written together. Every change is conditional:
// Insert fails if the saga already exists, and Update and Delete fail unless the saga still exists at the version Find
// (or the last Insert or Update) returned. The failure is a SagaConflictException, after which the message is handled
// again on the stored record, so two messages for the same saga can't overwrite each other. A store may reformat the JSON,
// as long as it reads back the same values.
public interface ISagaStateStore
{
    // Null when no saga with that name and key is stored.
    Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default);

    // Start a fresh version even when a deleted saga had the same name and key. Its old versions must no longer match.
    Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default);

    // Returns the version the saga now has.
    Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default);

    Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default);

    // Up to maxCount sagas that have unsent messages and were last changed before changedBefore: messages left behind
    // because sending failed or the application stopped, for the resender to send.
    Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default);
}
