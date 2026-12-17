using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Late4dTrain.Route66.Outbox.EntityFrameworkCore;

/// <summary>Stage producer work using an existing relational EF Core transaction.</summary>
public static class EntityFrameworkOutboxExtensions
{
    /// <summary>
    /// Reserve the operation before the callback runs. Call SaveChangesAsync inside the callback.
    /// The caller must commit the transaction on success or roll it back on any failure.
    /// This method leaves the transaction and context open and never dispatches messages.
    /// </summary>
    public static Task<ProducerResult> StageAsync(this IProducerOutbox producer, DbContext context,
        string key, string fingerprint, Func<IOutboxWriter, CancellationToken, Task> callback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(callback);
        cancellationToken.ThrowIfCancellationRequested();

        var transaction = context.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Begin a relational transaction on the DbContext before staging outbox work.");
        return producer.StageAsync(transaction.GetDbTransaction(), key, fingerprint, callback, cancellationToken);
    }
}
