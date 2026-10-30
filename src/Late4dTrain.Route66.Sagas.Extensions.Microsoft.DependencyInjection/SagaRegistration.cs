using System;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

// Maps the messages a saga handles to the key that finds its instance, e.g. StartsWith<OrderPlaced>(m => m.OrderId).
public class SagaRegistration<TSaga, TState>
    where TSaga : class
    where TState : class, new()
{
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly IServiceCollection _services;

    internal SagaRegistration(SagaDefinition<TSaga, TState> definition, IServiceCollection services)
    {
        _definition = definition;
        _services = services;
    }

    // The saga's name in the store, kept stable when the class is renamed. Defaults to the class's full name.
    public SagaRegistration<TSaga, TState> Named(string sagaName)
    {
        if (string.IsNullOrWhiteSpace(sagaName))
        {
            throw new ArgumentException("A saga name can't be empty.", nameof(sagaName));
        }

        _definition.Name = sagaName;
        return this;
    }

    // TMessage begins the saga when none is running for its key, and continues it when one is.
    public SagaRegistration<TSaga, TState> StartsWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, starts: true);
    }

    // TMessage continues a running saga; one that arrives when none is running for its key is logged and ignored.
    public SagaRegistration<TSaga, TState> ContinuesWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, starts: false);
    }

    private SagaRegistration<TSaga, TState> Map<TMessage>(Func<TMessage, object> sagaKey, bool starts) where TMessage : IMessage
    {
        var messageType = typeof(TMessage);
        if (!typeof(ISagaHandler<TState, TMessage>).IsAssignableFrom(typeof(TSaga)))
        {
            throw new InvalidOperationException($"{typeof(TSaga).FullName} maps {messageType.FullName} but doesn't implement ISagaHandler<{typeof(TState).Name}, {messageType.Name}>.");
        }

        Type handlerType;
        Type adapterType;
        if (typeof(ICommand).IsAssignableFrom(messageType))
        {
            handlerType = typeof(ICommandHandler<>).MakeGenericType(messageType);
            adapterType = typeof(SagaCommandHandler<,,>).MakeGenericType(typeof(TSaga), typeof(TState), messageType);
        }
        else if (typeof(IEvent).IsAssignableFrom(messageType))
        {
            handlerType = typeof(IEventHandler<>).MakeGenericType(messageType);
            adapterType = typeof(SagaEventHandler<,,>).MakeGenericType(typeof(TSaga), typeof(TState), messageType);
        }
        else
        {
            throw new InvalidOperationException($"A saga can only handle commands and events; {messageType.FullName} is neither.");
        }

        _definition.Map(messageType, message => sagaKey((TMessage)message), starts);
        _services.AddTransient(handlerType, adapterType);

        return this;
    }
}
