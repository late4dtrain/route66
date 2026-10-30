using System;
using System.Linq;
using Late4dTrain.Route66.Sagas;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SagaRoute66BuilderExtensions
{
    // Registers sagas and the store that keeps their state. A saga handles the messages it maps however they arrive, so
    // those messages still need routes: in-process, or received from a broker.
    public static void UseSagas(this Route66Builder builder, Action<Route66SagaOptions> configureOptions)
    {
        var options = new Route66SagaOptions(builder.Services);
        configureOptions(options);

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
