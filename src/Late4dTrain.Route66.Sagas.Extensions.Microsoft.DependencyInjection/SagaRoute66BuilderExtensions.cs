using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SagaRoute66BuilderExtensions
{
    // Registers sagas and the store that keeps their state. A saga handles the messages it maps however they arrive, so
    // those messages still need routes: in-process, or received from a broker.
    public static void UseSagas(this Route66Builder builder, Action<Route66SagaOptions> configureOptions)
    {
        var options = new Route66SagaOptions(builder.Services);
        configureOptions(options);

        if (options.HandledMessageIdsToKeep < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options.HandledMessageIdsToKeep), options.HandledMessageIdsToKeep, "A saga has to remember at least the last message it handled.");
        }

        builder.Services.TryAddSingleton(new SagaSettings(options.HandledMessageIdsToKeep));

        // Sends what sagas stored but couldn't send, while the host runs.
        var resendInterval = options.UnsentMessageResendInterval;
        builder.Services.TryAddSingleton(serviceProvider => new SagaUnsentMessageResender(
            serviceProvider.GetRequiredService<ISagaStateStore>(),
            serviceProvider.GetRequiredService<IRouter>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResender>() ?? (ILogger)NullLogger.Instance,
            resendInterval));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SagaUnsentMessageResendService>(serviceProvider => new SagaUnsentMessageResendService(
            serviceProvider.GetRequiredService<SagaUnsentMessageResender>(),
            serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System,
            serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<SagaUnsentMessageResendService>() ?? (ILogger)NullLogger.Instance)));

        builder.AddRegistrationCheck(() =>
        {
            if (builder.Services.All(serviceDescriptor => serviceDescriptor.ServiceType != typeof(ISagaStateStore)))
            {
                throw new InvalidOperationException("Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.");
            }

            foreach (var check in options.RegistrationChecks)
            {
                check();
            }
        });
    }
}
