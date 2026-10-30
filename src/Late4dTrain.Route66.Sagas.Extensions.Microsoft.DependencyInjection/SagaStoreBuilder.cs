using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Returned by every Use…Store method, for what to do with the chosen store.
public class SagaStoreBuilder
{
    private readonly IServiceCollection _services;

    internal SagaStoreBuilder(IServiceCollection services)
    {
        _services = services;
    }

    // Creates the store's table, collection or indexes at startup if they don't exist, before anything starts receiving.
    // Needs permission to create them; where the application's credentials don't have that, create them in your
    // migrations instead. Without the Generic Host, call EnsureSagaStoreCreatedAsync on the service provider.
    public SagaStoreBuilder EnsureCreated()
    {
        if (_services.All(serviceDescriptor => serviceDescriptor.ImplementationType != typeof(SagaStoreSchemaHostedService)))
        {
            // First among the hosted services, which start in registration order, so it runs before any receive loop.
            _services.Insert(0, ServiceDescriptor.Singleton<IHostedService, SagaStoreSchemaHostedService>());
        }

        return this;
    }
}
