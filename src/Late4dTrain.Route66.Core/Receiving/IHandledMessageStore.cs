namespace Late4dTrain.Route66.Receiving;

// Remembers which received messages this application has handled, so that a broker's redelivery of one can be skipped.
// RememberHandledMessages() registers one that keeps them in an IDistributedCache; implement it to keep them elsewhere.
// The processor supplies messageId as an opaque key derived from the producer's CloudEvents source and ID.
public interface IHandledMessageStore
{
    // Whether the message with this ID has been handled, as far as the store still remembers.
    Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken = default);

    // Called once the message's handlers have all succeeded.
    Task RememberAsync(string messageId, CancellationToken cancellationToken = default);
}
