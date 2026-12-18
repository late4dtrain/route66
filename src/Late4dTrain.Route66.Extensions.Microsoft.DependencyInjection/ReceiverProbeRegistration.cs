using System;
using System.Threading;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Expose one local probe per receiver without giving the health reader a second disposal lease.</summary>
public static class ReceiverProbeRegistration
{
    public static void AddRoute66Receiver<T>(this IServiceCollection services, string? endpointId, string physicalEndpoint,
        Func<IServiceProvider, T> create) where T : class, IReceiverProbe
    {
        // The key identifies this registration only. All mutable state belongs to the final service provider.
        var key = new object();
        services.AddKeyedSingleton<Probe>(key, (provider, _) => new Probe(endpointId, physicalEndpoint,
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IReceiverProbe>(provider => provider.GetRequiredKeyedService<Probe>(key));
        services.AddSingleton(provider =>
        {
            var receiver = create(provider);
            provider.GetRequiredKeyedService<Probe>(key).Attach(receiver);
            return receiver;
        });
    }

    private sealed class Probe : IReceivePathProbe
    {
        private readonly ReceiverSnapshot _initial;
        private IReceiverProbe? _receiver;

        public Probe(string? id, string endpoint, TimeProvider clock)
        {
            EndpointId = id;
            _initial = new ReceiverSnapshot(endpoint, ReceiverState.Stopped, clock.GetUtcNow(), ReceiverCause.None);
        }

        public string? EndpointId { get; }
        public ReceiverSnapshot Snapshot => Volatile.Read(ref _receiver)?.Snapshot ?? _initial;
        public ReceivePathSnapshot? ReceivePath => (Volatile.Read(ref _receiver) as IReceivePathProbe)?.ReceivePath;
        public int ActiveCallbacks => Volatile.Read(ref _receiver)?.ActiveCallbacks ?? 0;
        public void Attach(IReceiverProbe receiver) => Volatile.Write(ref _receiver, receiver);
    }
}
