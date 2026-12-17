using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.DependencyInjection;

// Returned by UseRabbitMq, for what to do with the broker it connects to.
public class Route66RabbitMqBuilder
{
    private readonly IServiceCollection _services;
    private readonly Route66RabbitMqOptions _options;
    private bool _ensureCreated;

    internal Route66RabbitMqBuilder(IServiceCollection services, Route66RabbitMqOptions options)
    {
        _services = services;
        _options = options;
    }

    // Declares the queues, exchanges and bindings this call's routes use at startup if they don't exist, before anything
    // starts receiving. Meant for development environments; production entities belong in your infrastructure code. Needs
    // the configure permission. Without the Generic Host, call EnsureRabbitMqEntitiesCreatedAsync on the service provider.
    public Route66RabbitMqBuilder EnsureCreated()
    {
        if (_ensureCreated)
        {
            return this;
        }

        _ensureCreated = true;
        // Built when resolved, so it also sees the routes configuration adds once AddRoute66's callback has finished.
        _services.AddSingleton(sp => new RabbitMqEntities(_options,
            RabbitMqRoute66BuilderExtensions.GetDeadLetterQueues(sp, _options.ConnectionString)));
        if (_services.All(serviceDescriptor => serviceDescriptor.ImplementationType != typeof(RabbitMqEntityCreationHostedService)))
        {
            // First among the hosted services, which start in registration order, so it runs before any receive loop.
            _services.Insert(0, ServiceDescriptor.Singleton<IHostedService, RabbitMqEntityCreationHostedService>());
        }

        return this;
    }
}
