using System;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.InProcess;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InProcessRoute66BuilderExtensions
{
    public static void UseInProcess(this Route66Builder builder, Action<Route66InProcessOptions> configureOptions)
    {
        var inProcessOptions = new Route66InProcessOptions();
        configureOptions(inProcessOptions);

        // Commands and queries need exactly one handler each, registered by the end of this AddRoute66 call.
        foreach (var commandType in inProcessOptions.CommandTypes)
        {
            builder.AddRegistrationCheck(() => HandlerRegistrationChecks.EnsureExactlyOneCommandHandler(builder.Services, commandType));
        }

        foreach (var (queryType, resultType) in inProcessOptions.Queries)
        {
            builder.AddRegistrationCheck(() => HandlerRegistrationChecks.EnsureExactlyOneQueryHandler(builder.Services, queryType, resultType));
        }

        // Uses the application's TimeProvider and logging when they are registered.
        builder.Services.TryAddSingleton(serviceProvider => new InProcessScheduler(
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<InProcessScheduler>() ?? NullLogger<InProcessScheduler>.Instance));

        foreach (var commandType in inProcessOptions.CommandTypes)
        {
            builder.AddCommandRoute(commandType, serviceProvider =>
                new InProcessCommandTransport(
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetRequiredService<InProcessScheduler>()));
        }

        foreach (var (queryType, _) in inProcessOptions.Queries)
        {
            builder.AddQueryRoute(queryType, serviceProvider =>
                new InProcessQueryTransport(serviceProvider.GetRequiredService<HandlerRunner>()));
        }

        foreach (var eventType in inProcessOptions.EventTypes)
        {
            builder.AddEventRoute(eventType, serviceProvider =>
                new InProcessEventTransport(
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetRequiredService<InProcessScheduler>()));
        }
    }
}
