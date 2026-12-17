using System;
using System.Linq;
using Azure.Core;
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
        if (_options.Namespace is not null)
            throw new InvalidOperationException("Supply a separate administration credential to EnsureCreated.");
        return EnableCreation(null);
    }

    /// <summary>Explicit provisioning credential, independent of the receive and publish clients.</summary>
    public Route66AzureServiceBusBuilder EnsureCreated(TokenCredential credential)
    {
        if (credential is null) throw new ArgumentNullException(nameof(credential));
        return EnsureCreated(_ => credential);
    }

    public Route66AzureServiceBusBuilder EnsureCreated(Func<IServiceProvider, TokenCredential> credentialFactory)
    {
        if (_options.Namespace is null)
            throw new InvalidOperationException("Administration by credential requires a fully qualified namespace registration.");
        return EnableCreation(credentialFactory ?? throw new ArgumentNullException(nameof(credentialFactory)));
    }

    private Route66AzureServiceBusBuilder EnableCreation(Func<IServiceProvider, TokenCredential>? credentialFactory)
    {
        if (_ensureCreated)
        {
            return this;
        }

        _ensureCreated = true;
        // Built when resolved, so it also sees the routes configuration adds once AddRoute66's callback has finished.
        _services.AddSingleton(_ => new ServiceBusEntities(_options, credentialFactory));
        if (_services.All(serviceDescriptor => serviceDescriptor.ImplementationType != typeof(ServiceBusEntityCreationHostedService)))
        {
            // First among the hosted services, which start in registration order, so it runs before any receive loop.
            _services.Insert(0, ServiceDescriptor.Singleton<IHostedService, ServiceBusEntityCreationHostedService>());
        }

        return this;
    }
}
