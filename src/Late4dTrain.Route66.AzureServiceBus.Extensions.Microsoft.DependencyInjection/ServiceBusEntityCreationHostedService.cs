using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Creates the Service Bus entities when the host starts; registered by EnsureCreated().
internal class ServiceBusEntityCreationHostedService : IHostedService
{
    private readonly IServiceProvider _serviceProvider;

    public ServiceBusEntityCreationHostedService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return _serviceProvider.EnsureServiceBusEntitiesCreatedAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
