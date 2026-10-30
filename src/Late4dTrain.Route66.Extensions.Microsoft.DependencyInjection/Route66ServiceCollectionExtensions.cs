using System;
using System.Linq;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Route66ServiceCollectionExtensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services, Action<Route66Builder> configure)
    {
        var builder = new Route66Builder(services, GetOrAddRouteRegistry(services));
        configure(builder);
        builder.RunRegistrationChecks();

        return services;
    }

    // Every AddRoute66 call adds to the same registry, so all transports share a single router.
    private static Route66RouteRegistry GetOrAddRouteRegistry(IServiceCollection services)
    {
        var routes = services
            .Where(serviceDescriptor => serviceDescriptor.ServiceType == typeof(Route66RouteRegistry))
            .Select(serviceDescriptor => serviceDescriptor.ImplementationInstance)
            .OfType<Route66RouteRegistry>()
            .FirstOrDefault();

        if (routes is not null)
        {
            return routes;
        }

        routes = new Route66RouteRegistry();
        services.AddSingleton(routes);
        services.AddSingleton(_ => routes.BuildEnvelopeFactory());
        // One set of instruments per service provider, from its IMeterFactory when AddMetrics() registered one.
        services.TryAddSingleton(serviceProvider => new Route66Metrics(serviceProvider.GetService<IMeterFactory>()));
        services.AddSingleton(serviceProvider => new HandlerRunner(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<HandlerRunner>(),
            serviceProvider.GetRequiredService<Route66Metrics>()));
        services.AddSingleton(serviceProvider => routes.BuildRouter(serviceProvider));
        services.AddSingleton<IRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<ICommandRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<IEventRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<IQueryRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());

        return routes;
    }
}
