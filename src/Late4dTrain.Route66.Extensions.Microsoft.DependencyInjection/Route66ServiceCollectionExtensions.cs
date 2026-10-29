using System;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Route66ServiceCollectionExtensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services, Action<Route66Builder> configure)
    {
        configure(new Route66Builder(services));

        return services;
    }
}
