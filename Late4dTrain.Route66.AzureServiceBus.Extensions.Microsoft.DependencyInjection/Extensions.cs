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
    public static void UseAzureServiceBus(this Route66Options options, string connectionString, Action<Route66AzureServiceBusOptions> configureOptions)
    {
        var azureServiceBusOptions = new Route66AzureServiceBusOptions();
        configureOptions(azureServiceBusOptions);
        options.ConnectionString = connectionString;
    }
}

public class Route66AzureServiceBusOptions
{
}
