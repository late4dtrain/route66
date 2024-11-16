using System;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class Extensions
{
    public static IServiceCollection AddRoute66(this IServiceCollection services,
        Action<Route66Options> configureOptions)
    {


        return services;
    }
}

public static class Route66OptionsExtensions
{
    public static void UseAzureServiceBus(this Route66Options options, string connectionString)
    {
        options.ConnectionString = connectionString;
    }
}
