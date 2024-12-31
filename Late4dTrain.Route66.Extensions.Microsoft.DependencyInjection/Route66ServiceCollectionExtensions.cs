using System;
using System.Diagnostics.CodeAnalysis;
using Late4dTrain.Route66.Abstractions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection;

public static class Route66ServiceCollectionExtensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services,
        Action<Route66Options> configureOptions)
    {
        var options = new Route66Options(new Route66DependencyInjectionContext(services));

        configureOptions(options);

        return services;
    }
}

public class Route66DependencyInjectionContext : IRoute66OptionsContext
{
    public Route66DependencyInjectionContext(IServiceCollection services)
    {
        Services = services;
    }

    [SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
    public IServiceCollection Services { get; }
}
