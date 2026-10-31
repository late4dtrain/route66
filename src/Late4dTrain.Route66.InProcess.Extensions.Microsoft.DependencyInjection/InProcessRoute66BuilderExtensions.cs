using System;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.InProcess;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class InProcessRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseInProcess reads, when there is one.
    public const string ConfigurationSection = "InProcess";

    // When AddRoute66 was given configuration, the InProcess section can list more messages to dispatch in-process, by
    // their CloudEvents type name: MessageTypes, a list of names; see Route66Builder.GetMessageType.
    public static void UseInProcess(this Route66Builder builder, Action<Route66InProcessOptions>? configureOptions = null)
    {
        var inProcessOptions = new Route66InProcessOptions();
        configureOptions?.Invoke(inProcessOptions);
        builder.WhenRegisteringHandlers(() => Route66HandlerRegistration.RegisterAll(builder.Services, inProcessOptions.HandlerRegistrations));

        if (builder.Configuration is null)
        {
            AddRoutes(builder, inProcessOptions);
            return;
        }

        var section = builder.Configuration.GetSection(ConfigurationSection);
        section.EnsureOnlyKnownSettings("MessageTypes");

        // Message type names only settle once AddRoute66's callback has finished.
        builder.WhenConfigured(() =>
        {
            foreach (var messageTypeName in section.GetEntries("MessageTypes"))
            {
                inProcessOptions.RegisterHandlersFor(builder.GetMessageType(messageTypeName.Value ?? string.Empty, messageTypeName.Path));
            }

            AddRoutes(builder, inProcessOptions);
        });
    }

    private static void AddRoutes(Route66Builder builder, Route66InProcessOptions inProcessOptions)
    {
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
