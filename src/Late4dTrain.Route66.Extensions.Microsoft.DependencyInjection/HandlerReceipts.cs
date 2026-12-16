using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Handling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Late4dTrain.Route66.DependencyInjection;

// Both packages own the incoming receipt. Starting two independent transactions for one
// message could leave one committed and the other rolled back.
internal sealed class HandlerReceipts
{
    private readonly HashSet<Type> _contracts;
    private readonly bool _inbox;

    private HandlerReceipts(IEnumerable<Type> contracts, bool inbox)
    {
        _contracts = new HashSet<Type>(contracts);
        _inbox = inbox;
    }

    public static void Register(IServiceCollection services, IEnumerable<Type> contracts, bool inbox)
    {
        var registration = new HandlerReceipts(contracts, inbox);
        foreach (var existing in services.Where(d => d.ServiceType == typeof(HandlerReceipts))
                     .Select(d => d.ImplementationInstance).OfType<HandlerReceipts>())
        {
            if (existing._inbox == inbox)
            {
                throw new InvalidOperationException($"Configure {(inbox ? "UseInbox" : "UseOutbox")} once per service collection.");
            }

            if (existing._contracts.Count == 0 || registration._contracts.Count == 0 || existing._contracts.Overlaps(registration._contracts))
            {
                throw new InvalidOperationException("UseInbox and UseOutbox require disjoint For<T>() selections. The outbox already stores a receipt.");
            }
        }

        services.AddSingleton(registration);
    }

    // Freeze each completed AddRoute66 configuration. A previously built provider keeps
    // its own selection even if the service collection is reused or cleared.
    public static void ConfigureInbox(IServiceCollection services)
    {
        var inbox = services.Where(d => d.ServiceType == typeof(HandlerReceipts))
            .Select(d => d.ImplementationInstance).OfType<HandlerReceipts>().SingleOrDefault(r => r._inbox);
        if (inbox is null)
        {
            return;
        }

        var ordinary = new HashSet<Type>();
        var sagaCommands = new HashSet<Type>();
        foreach (var descriptor in services)
        {
            var type = descriptor.ServiceType;
            if (descriptor.IsKeyedService || !type.IsConstructedGenericType)
            {
                continue;
            }

            var definition = type.GetGenericTypeDefinition();
            if (definition != typeof(ICommandHandler<>) && definition != typeof(IEventHandler<>))
            {
                continue;
            }

            var contract = type.GenericTypeArguments[0];
            if (!typeof(IManagesOwnOutbox).IsAssignableFrom(descriptor.ImplementationType))
            {
                ordinary.Add(contract);
            }
            else if (definition == typeof(ICommandHandler<>))
            {
                sagaCommands.Add(contract);
            }
        }

        services.Replace(ServiceDescriptor.Singleton<InboxSelection>(provider =>
        {
            var registered = provider.GetService<IServiceProviderIsService>();
            return contract =>
            {
                if (inbox._contracts.Count > 0 && !inbox._contracts.Contains(contract) || sagaCommands.Contains(contract))
                {
                    return InboxMode.None;
                }

                if (ordinary.Contains(contract) || typeof(ICommand).IsAssignableFrom(contract))
                {
                    return InboxMode.Reserve;
                }

                // An open generic or later registration can add an ordinary subscriber to
                // an otherwise saga-only event. Let DI apply the actual generic constraints.
                return registered?.IsService(typeof(IEventHandler<>).MakeGenericType(contract)) == false
                    ? InboxMode.None
                    : InboxMode.CheckSubscribers;
            };
        }));
    }
}
