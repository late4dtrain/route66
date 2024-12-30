using System;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection;

public static class Route66ServiceCollectionExtensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services,
        Action<Route66Options> configureOptions)
    {


        configureOptions();
        return services;
    }
}
