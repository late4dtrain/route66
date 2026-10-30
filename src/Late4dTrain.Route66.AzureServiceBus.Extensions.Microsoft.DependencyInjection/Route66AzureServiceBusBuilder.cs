using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Returned by UseAzureServiceBus, for what to do with the namespace it connects to.
public class Route66AzureServiceBusBuilder
{
    private readonly IServiceCollection _services;
    private readonly Route66AzureServiceBusOptions _options;
    private bool _ensureCreated;

    internal Route66AzureServiceBusBuilder(IServiceCollection services, Route66AzureServiceBusOptions options)
    {
        _services = services;
        _options = options;
    }

    // Creates the queues, topics and subscriptions this call's routes use at startup if they don't exist, before anything
    // starts receiving. Meant for development environments; production entities belong in your infrastructure code. Needs
    // the Manage claim. Without the Generic Host, call EnsureServiceBusEntitiesCreatedAsync on the service provider.
    public Route66AzureServiceBusBuilder EnsureCreated()
    {
        if (_ensureCreated)
        {
            return this;
        }

        _ensureCreated = true;
        // Built when resolved, so it also sees the routes configuration adds once AddRoute66's callback has finished.
        _services.AddSingleton(_ => new ServiceBusEntities(_options));
        if (_services.All(serviceDescriptor => serviceDescriptor.ImplementationType != typeof(ServiceBusEntityCreationHostedService)))
        {
            // First among the hosted services, which start in registration order, so it runs before any receive loop.
            _services.Insert(0, ServiceDescriptor.Singleton<IHostedService, ServiceBusEntityCreationHostedService>());
        }

        return this;
    }
}
