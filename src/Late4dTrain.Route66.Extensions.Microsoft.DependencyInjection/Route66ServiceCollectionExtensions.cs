using Late4dTrain.Route66.Execution;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.Configuration;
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
        builder.Finish();

        return services;
    }

    // Takes Route66's settings from configuration, such as builder.Configuration.GetSection("Route66"), which
    // appsettings.json, environment variables (Route66__MessageTypePrefix) and any other configuration source can fill.
    // Use… methods without a connection string read their own subsections of it. configure can add to all of it in code.
    public static IServiceCollection AddRoute66(this IServiceCollection services, IConfiguration configuration, Action<Route66Builder>? configure = null)
    {
        var builder = new Route66Builder(services, GetOrAddRouteRegistry(services), configuration);
        ApplySettings(builder, configuration);
        configure?.Invoke(builder);
        builder.Finish();

        return services;
    }

    // Subsections belong to the Use… methods, so only the settings at this level are checked here.
    private static void ApplySettings(Route66Builder builder, IConfiguration configuration)
    {
        var knownSettings = new[] { "Source", "MessageTypePrefix", "RememberHandledMessagesFor", "MessageTypeAssemblies" };
        var unknownPaths = configuration.GetChildren()
            .Where(setting => setting.Value is not null && !knownSettings.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
            .Select(setting => setting.Path)
            .ToList();
        if (unknownPaths.Count > 0)
        {
            throw new InvalidOperationException(
                $"{string.Join(", ", unknownPaths)} {(unknownPaths.Count == 1 ? "isn't a setting" : "aren't settings")} Route66 knows. The settings here are: {string.Join(", ", knownSettings)}, and a section for each Use… method.");
        }

        if (configuration["Source"] is { Length: > 0 } source)
        {
            if (!Uri.TryCreate(source, UriKind.RelativeOrAbsolute, out var sourceUri))
            {
                throw new InvalidOperationException($"{configuration.PathOf("Source")} is \"{source}\", which isn't a URI-reference.");
            }

            builder.Source = sourceUri;
        }

        if (configuration["MessageTypePrefix"] is { Length: > 0 } prefix)
        {
            builder.MessageTypePrefix = prefix;
        }

        if (configuration.GetValue<TimeSpan?>("RememberHandledMessagesFor") is { } window)
        {
            builder.RememberHandledMessages(window);
        }

        foreach (var assemblyName in configuration.GetEntries("MessageTypeAssemblies"))
        {
            try
            {
                builder.AddMessageTypesFrom(Assembly.Load(new AssemblyName(assemblyName.Value!)));
            }
            catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException or ArgumentException)
            {
                throw new InvalidOperationException($"{assemblyName.Path} is \"{assemblyName.Value}\", which can't be loaded: {exception.Message}", exception);
            }
        }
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
        services.AddSingleton(provider => provider.GetRequiredService<Route66RouteRegistry.Snapshot>().BuildEnvelopeFactory());
        // One set of instruments per service provider, from its IMeterFactory when AddMetrics() registered one.
        services.TryAddSingleton(serviceProvider => new Route66Metrics(serviceProvider.GetService<IMeterFactory>()));
        services.AddSingleton(serviceProvider =>
        {
            var scopes = serviceProvider.GetRequiredService<IServiceScopeFactory>();
            var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<HandlerRunner>();
            var metrics = serviceProvider.GetRequiredService<Route66Metrics>();
            var policyFor = serviceProvider.GetRequiredService<Route66RouteRegistry.Snapshot>().PolicyFor;
            return new HandlerRunner(scopes, logger, metrics, policyFor, serviceProvider.GetService<TimeProvider>(),
                serviceProvider.GetService<ExecutionPolicySelector>(),
                serviceProvider.GetService<EndpointExecutionPolicySelector>(), serviceProvider.GetService<EndpointRetrySelector>());
        });
        services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<Route66RouteRegistry.Snapshot>().BuildRouter(serviceProvider));
        services.AddSingleton<IRoute66Router>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<ICommandRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<IEventRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<IQueryRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());
        services.AddSingleton<IBatchRouter>(serviceProvider => serviceProvider.GetRequiredService<Route66Router>());

        return routes;
    }
}
