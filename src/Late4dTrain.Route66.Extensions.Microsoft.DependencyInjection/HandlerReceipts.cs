using Late4dTrain.Route66.Execution;
using System;
using System.Collections.Generic;
using System.Linq;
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
        // Only saga mappings are stable here. The provider can still gain or lose
        // ordinary subscribers, including an explicitly registered IEnumerable.
        var sagas = services.Where(d => !d.IsKeyedService && d.ServiceType.IsConstructedGenericType
                && d.ServiceType.GetGenericTypeDefinition() == typeof(IDuplicateRecovery<>))
            .Select(d => d.ServiceType.GenericTypeArguments[0]).ToHashSet();

        services.Replace(ServiceDescriptor.Singleton<ReceiptSelection>(contract =>
        {
            if (inbox?.Includes(contract) == true)
            {
                if (sagas.Contains(contract))
                {
                    return ReceiptMode.InboxWithSaga;
                }

                // Commands require exactly one handler. Events need the final DI
                // enumeration to tell empty, ordinary and saga-only groups apart.
                return typeof(ICommand).IsAssignableFrom(contract)
                    ? ReceiptMode.ReserveInbox
                    : ReceiptMode.CheckInboxHandlers;
            }

            return sagas.Contains(contract) && outbox?.Includes(contract) == true
                ? ReceiptMode.OutboxWithSaga
                : ReceiptMode.None;
        }));
    }

    private bool Includes(Type contract) => _contracts.Count == 0 || _contracts.Contains(contract);
}
