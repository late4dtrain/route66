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
    public static void ConfigureSelection(IServiceCollection services)
    {
        var registrations = services.Where(d => d.ServiceType == typeof(HandlerReceipts))
            .Select(d => d.ImplementationInstance).OfType<HandlerReceipts>().ToArray();
        if (registrations.Length == 0)
        {
            return;
        }

        var inbox = registrations.SingleOrDefault(r => r._inbox);
        var outbox = registrations.SingleOrDefault(r => !r._inbox);
        var ordinary = new HashSet<Type>();
        var sagas = new HashSet<Type>();
        foreach (var descriptor in services)
        {
            var type = descriptor.ServiceType;
            if (descriptor.IsKeyedService || !type.IsConstructedGenericType)
            {
                continue;
            }

            var definition = type.GetGenericTypeDefinition();
            if (definition == typeof(ISagaMessageRecovery<>))
            {
                sagas.Add(type.GenericTypeArguments[0]);
                continue;
            }

            if (definition != typeof(ICommandHandler<>) && definition != typeof(IEventHandler<>))
            {
                continue;
            }

            var contract = type.GenericTypeArguments[0];
            if (!typeof(IManagesOwnOutbox).IsAssignableFrom(descriptor.ImplementationType))
            {
                ordinary.Add(contract);
            }
            else
            {
                sagas.Add(contract);
            }
        }

        services.Replace(ServiceDescriptor.Singleton<ReceiptSelection>(provider =>
        {
            var registered = provider.GetService<IServiceProviderIsService>();
            return contract =>
            {
                if (sagas.Contains(contract) && outbox?.Includes(contract) == true)
                {
                    return ReceiptMode.OutboxWithSaga;
                }

                if (inbox?.Includes(contract) != true)
                {
                    return ReceiptMode.None;
                }

                if (sagas.Contains(contract))
                {
                    return ReceiptMode.CheckInboxHandlers;
                }

                if (ordinary.Contains(contract) || typeof(ICommand).IsAssignableFrom(contract))
                {
                    return ReceiptMode.ReserveInbox;
                }

                // An open generic or later registration can add an ordinary subscriber to
                // an otherwise saga-only event. Let DI apply the actual generic constraints.
                return registered?.IsService(typeof(IEventHandler<>).MakeGenericType(contract)) == false
                    ? ReceiptMode.None
                    : ReceiptMode.CheckInboxHandlers;
            };
        }));
    }

    private bool Includes(Type contract) => _contracts.Count == 0 || _contracts.Contains(contract);
}
