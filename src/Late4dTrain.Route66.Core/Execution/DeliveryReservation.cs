namespace Late4dTrain.Route66.Execution;

/// <summary>Optional stable reference shared by wrappers for the same underlying reservation space.</summary>
public interface IReservationDomain
{
    object ReservationDomain { get; }
}

/// <summary>Detect a nested delivery waiting for its own ancestor, independently of outgoing capture.</summary>
public sealed class DeliveryReservation : IDisposable
{
    private static readonly AsyncLocal<DeliveryReservation?> Current = new();
    private readonly DeliveryReservation? _parent;
    private readonly string _owner;
    private readonly string _id;
    private volatile object? _domain;

    // Separate instances of a durable provider can address the very same records.
    public static object DomainFor<TStore>(TStore store) where TStore : class =>
        store is IReservationDomain custom ? custom.ReservationDomain : typeof(TStore);

    public DeliveryReservation(object domain, string owner, string id)
    {
        _parent = Current.Value;
        _domain = domain;
        _owner = owner;
        _id = id;
        Current.Value = this;
    }

    public static void CheckAvailable(object domain, string owner, string id)
    {
        for (var entry = Current.Value; entry is not null; entry = entry._parent)
        {
            if (ReferenceEquals(entry._domain, domain) && entry._owner == owner && entry._id == id)
            {
                throw new InvalidOperationException("A nested delivery cannot reuse a message ID reserved by its caller.");
            }
        }
    }

    public void Dispose()
    {
        // A scheduler may retain a copy of the execution context after the transaction ends.
        _domain = null;
        Current.Value = _parent;
    }
}
