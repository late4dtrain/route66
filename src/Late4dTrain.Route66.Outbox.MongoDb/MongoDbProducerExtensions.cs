using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

public static class MongoDbProducerExtensions
{
    /// <summary>Stage a producer operation in the caller's active MongoDB transaction. The caller owns commit and rollback.</summary>
    public static Task<ProducerResult> StageAsync(this IProducerOutbox producer, IClientSessionHandle transaction,
        string key, string fingerprint, Func<IOutboxWriter, CancellationToken, Task> callback,
        CancellationToken cancellationToken = default) =>
        producer.StageInTransactionAsync(transaction, key, fingerprint, callback, cancellationToken);
}
