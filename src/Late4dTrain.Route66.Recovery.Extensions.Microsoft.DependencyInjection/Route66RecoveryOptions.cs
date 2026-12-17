using Late4dTrain.Route66.Recovery;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public sealed class Route66RecoveryOptions
{
    private ServiceDescriptor? _store;
    internal bool AllowVolatile { get; private set; }
    internal ServiceDescriptor Registration => _store ?? throw new InvalidOperationException("Select a recovery store.");
    public RecoveryPolicy Policy { get; } = new();

    internal Route66RecoveryOptions(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("Recovery");
        if (section is null) return;
        section.EnsureOnlyKnownSettings("MaxAttempts", "MaxAge", "InitialDelay", "MaxDelay", "BackoffMultiplier",
            "JitterRatio", "Retention", "LeaseDuration", "PollInterval", "BatchSize", "MaxBodyBytes", "EnsureCreated");
        section.Bind(Policy);
        Policy.EnsureCreated = section.GetOptionalFlag("EnsureCreated");
    }

    private void Select(ServiceDescriptor registration)
    {
        if (_store is not null) throw new InvalidOperationException("Select exactly one recovery store.");
        _store = registration;
    }

    public void UseStore(IRecoveryStore store) =>
        Select(ServiceDescriptor.Singleton(store ?? throw new ArgumentNullException(nameof(store))));

    public void UseStore(Func<IServiceProvider, IRecoveryStore> factory) =>
        Select(ServiceDescriptor.Singleton(factory ?? throw new ArgumentNullException(nameof(factory))));

    /// <summary>Explicit permission to settle against a volatile record. Only for isolated tests.</summary>
    public void UseInMemoryStoreForTests(InMemoryRecoveryStore? store = null)
    {
        UseStore(store ?? new InMemoryRecoveryStore());
        AllowVolatile = true;
    }
}
