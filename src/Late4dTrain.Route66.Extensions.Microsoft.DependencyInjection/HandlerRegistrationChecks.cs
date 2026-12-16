using System;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

// Used wherever a command or query gets handled in this application, through Direct or received from a broker: each needs
// exactly one handler by the end of the AddRoute66 configuration call.
public static class HandlerRegistrationChecks
{
    public static void EnsureExactlyOneCommandHandler(IServiceCollection services, Type commandType)
    {
        EnsureExactlyOneHandler(services, typeof(ICommandHandler<>).MakeGenericType(commandType), "command", commandType);
    }

    public static void EnsureExactlyOneQueryHandler(IServiceCollection services, Type queryType, Type resultType)
    {
        EnsureExactlyOneHandler(services, typeof(IQueryHandler<,>).MakeGenericType(queryType, resultType), "query", queryType);
    }

    private static void EnsureExactlyOneHandler(IServiceCollection services, Type handlerServiceType, string messageKind, Type messageType)
    {
        // HandlerRunner resolves the closed contract without a key.
        var registrations = services.Count(descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == handlerServiceType);

        if (registrations == 0)
        {
            throw new InvalidOperationException($"No {messageKind} handler registered for {messageKind} type {messageType.FullName}");
        }

        if (registrations > 1)
        {
            throw new InvalidOperationException($"Multiple {messageKind} handlers registered for {messageKind} type {messageType.FullName}. Exactly one handler is required.");
        }
    }
}
