using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Declares the RabbitMQ queues, exchanges and bindings when the host starts; registered by EnsureCreated().
internal class RabbitMqEntityCreationHostedService : IHostedService
{
    private readonly IServiceProvider _serviceProvider;

    public RabbitMqEntityCreationHostedService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return _serviceProvider.EnsureRabbitMqEntitiesCreatedAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
