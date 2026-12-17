using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.AzureServiceBus;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Starts receiving when the host starts, and stops when it stops, after the messages being handled have finished.
internal class ServiceBusReceiveHostedService : IHostedService
{
    private readonly IReadOnlyList<ServiceBusReceiveLoop> _receiveLoops;

    public ServiceBusReceiveHostedService(IEnumerable<ServiceBusReceiveLoop> receiveLoops)
    {
        _receiveLoops = receiveLoops.ToList();
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Validate every endpoint before opening the first consumer.
        foreach (var receiveLoop in _receiveLoops)
        {
            cancellationToken.ThrowIfCancellationRequested();
            receiveLoop.ValidateHandlers();
        }

        foreach (var receiveLoop in _receiveLoops)
        {
            await receiveLoop.StartAsync(cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.WhenAll(_receiveLoops.Select(receiveLoop => receiveLoop.StopAsync(cancellationToken)));
    }
}
