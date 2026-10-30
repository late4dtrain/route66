using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Creates the saga store's schema when the host starts; registered by EnsureCreated().
internal class SagaStoreSchemaHostedService : IHostedService
{
    private readonly IServiceProvider _serviceProvider;

    public SagaStoreSchemaHostedService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return _serviceProvider.EnsureSagaStoreCreatedAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
