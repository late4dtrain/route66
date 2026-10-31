using System;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Direct;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class DirectRoute66BuilderExtensions
{
    // The subsection of AddRoute66's configuration that UseDirect reads, when there is one.
    public const string ConfigurationSection = "Direct";

    // When AddRoute66 was given configuration, the Direct section can list more messages to dispatch directly, by
    // their CloudEvents type name: MessageTypes, a list of names; see Route66Builder.GetMessageType.
    public static void UseDirect(this Route66Builder builder, Action<Route66DirectOptions>? configureOptions = null)
    {
        var directOptions = new Route66DirectOptions();
        configureOptions?.Invoke(directOptions);
        builder.WhenRegisteringHandlers(() =>
        {
            foreach (var registration in directOptions.HandlerRegistrations)
            {
                registration.Complete();
            }

            Route66HandlerRegistration.RegisterAll(builder.Services, directOptions.HandlerRegistrations);
        });

        if (builder.Configuration is null)
        {
            AddRoutes(builder, directOptions);
            return;
        }

        var section = builder.Configuration.GetSection(ConfigurationSection);
        section.EnsureOnlyKnownSettings("MessageTypes");

        // Message type names only settle once AddRoute66's callback has finished.
        builder.WhenConfigured(() =>
        {
            foreach (var messageTypeName in section.GetEntries("MessageTypes"))
            {
                directOptions.AddDirectRoute(builder.GetMessageType(messageTypeName.Value ?? string.Empty, messageTypeName.Path));
            }

            AddRoutes(builder, directOptions);
        });
    }

    private static void AddRoutes(Route66Builder builder, Route66DirectOptions directOptions)
    {
        // Commands and queries need exactly one handler each, registered by the end of this AddRoute66 call.
        foreach (var commandType in directOptions.CommandTypes)
        {
            builder.AddRegistrationCheck(() => HandlerRegistrationChecks.EnsureExactlyOneCommandHandler(builder.Services, commandType));
        }

        foreach (var (queryType, resultType) in directOptions.Queries)
        {
            builder.AddRegistrationCheck(() => HandlerRegistrationChecks.EnsureExactlyOneQueryHandler(builder.Services, queryType, resultType));
        }

        // Uses the application's TimeProvider and logging when they are registered.
        builder.Services.TryAddSingleton(serviceProvider => new DirectScheduler(
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<DirectScheduler>() ?? NullLogger<DirectScheduler>.Instance));

        foreach (var commandType in directOptions.CommandTypes)
        {
            builder.AddCommandRoute(commandType, serviceProvider =>
                new DirectCommandTransport(
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetRequiredService<DirectScheduler>()));
        }

        foreach (var (queryType, _) in directOptions.Queries)
        {
            builder.AddQueryRoute(queryType, serviceProvider =>
                new DirectQueryTransport(serviceProvider.GetRequiredService<HandlerRunner>()));
        }

        foreach (var eventType in directOptions.EventTypes)
        {
            builder.AddEventRoute(eventType, serviceProvider =>
                new DirectEventTransport(
                    serviceProvider.GetRequiredService<HandlerRunner>(),
                    serviceProvider.GetRequiredService<DirectScheduler>()));
        }
    }
}
