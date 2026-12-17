namespace Late4dTrain.Route66.Execution;

/// <summary>Optional stable key shared by wrappers for the same underlying reservation space.</summary>
public interface IReservationDomain
{
    object ReservationDomain { get; }
}

/// <summary>Detect a nested delivery waiting for its own ancestor, independently of outgoing capture.</summary>
public sealed class DeliveryReservation : IDisposable
{
    private static readonly AsyncLocal<DeliveryReservation?> Current = new();
    private static readonly object UnknownDomain = new();
    private readonly DeliveryReservation? _parent;
    private readonly string _owner;
    private readonly string _id;
    private volatile object? _domain;

    /// <summary>Stores without a domain may wrap any other store, including a known resource.</summary>
    public static object DomainFor<TStore>(TStore store) where TStore : class =>
        (store as IReservationDomain)?.ReservationDomain ?? UnknownDomain;

    /// <summary>
    /// Identify a resource across providers sharing a lock. Supply the same explicit domain for all
    /// aliases of a location. Unknown locations cannot safely be treated as independent.
    /// </summary>
    public static object ForResource(object resource, object? location, string? reservationDomain = null)
    {
        if (reservationDomain is not null && string.IsNullOrWhiteSpace(reservationDomain))
        {
            throw new ArgumentException("ReservationDomain cannot be blank.", nameof(reservationDomain));
        }

        return new Resource(resource, location, reservationDomain);
    }

    private sealed class Resource
    {
        private readonly object _key;
        private readonly object? _location;
        private readonly string? _domain;

        public Resource(object key, object? location, string? domain)
        {
            _key = key;
            _location = location;
            _domain = domain;
        }

        // An unknown location overlaps every location of the same resource. This is
        // deliberately a conflict check, since that relation is not transitive.
        public bool ConflictsWith(Resource other)
        {
            if (!Equals(_key, other._key))
            {
                return false;
            }

            if (_domain is not null && other._domain is not null)
            {
                return _domain == other._domain;
            }

            return _location is null || other._location is null || Equals(_location, other._location);
        }
    }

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
            if (entry._owner != owner || entry._id != id)
            {
                continue;
            }

            var active = entry._domain;
            if (active is not null && Conflicts(active, domain))
            {
                throw new InvalidOperationException("A nested delivery cannot reuse a message ID reserved by its caller.");
            }
        }
    }

    private static bool Conflicts(object active, object domain)
    {
        if (active == UnknownDomain || domain == UnknownDomain)
        {
            return true;
        }

        return active is Resource current && domain is Resource next ? current.ConflictsWith(next) : Equals(active, domain);
    }

    public void Dispose()
    {
        // A scheduler may retain a copy of the execution context after the transaction ends.
        _domain = null;
        Current.Value = _parent;
    }
}
