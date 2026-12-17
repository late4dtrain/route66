using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Starts consuming when the host starts, failing the start if the broker can't be reached, and stops when it stops,
// after the messages being handled have finished.
internal class RabbitMqReceiveHostedService : IHostedService
{
    private readonly IReadOnlyList<RabbitMqReceiveLoop> _receiveLoops;

    public RabbitMqReceiveHostedService(IEnumerable<RabbitMqReceiveLoop> receiveLoops)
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
