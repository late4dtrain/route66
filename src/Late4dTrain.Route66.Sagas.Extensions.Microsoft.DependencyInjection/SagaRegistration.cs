using Late4dTrain.Route66.Execution;
using System;
using System.Linq;
using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

// Maps the messages a saga handles to the key that finds its instance, e.g. StartsWith<OrderPlaced>(m => m.OrderId).
public class SagaRegistration<TSaga, TState>
    where TSaga : class
    where TState : class, new()
{
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly IServiceCollection _services;
    private bool _complete;

    internal void Complete() => _complete = true;

    private void EnsureConfiguring()
    {
        if (_complete)
        {
            throw new InvalidOperationException("Saga mappings cannot change after registration.");
        }
    }

    internal SagaRegistration(SagaDefinition<TSaga, TState> definition, IServiceCollection services)
    {
        _definition = definition;
        _services = services;
    }

    // The saga's name in the store, kept stable when the class is renamed. Defaults to the class's full name.
    public SagaRegistration<TSaga, TState> Named(string sagaName)
    {
        EnsureConfiguring();
        if (string.IsNullOrWhiteSpace(sagaName))
        {
            throw new ArgumentException("A saga name can't be empty.", nameof(sagaName));
        }

        _definition.Name = sagaName;
        return this;
    }

    /// <summary>Apply one key format to all steps, including those already mapped. Defaults to SagaKeyFormat.Default.</summary>
    public SagaRegistration<TSaga, TState> UseKeyFormat(SagaKeyFormat format)
    {
        EnsureConfiguring();
        _definition.KeyFormat = format ?? throw new ArgumentNullException(nameof(format));
        return this;
    }

    /// <summary>Choose how a continuation, completion or cancellation handles absent state.</summary>
    public SagaRegistration<TSaga, TState> WhenMissing(SagaMissingState action)
    {
        EnsureConfiguring();
        if (!Enum.IsDefined(typeof(SagaMissingState), action))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }
        _definition.MissingState = action;
        return this;
    }

    public SagaRegistration<TSaga, TState> RetainCompletion(TimeSpan retention, bool allowKeyReuse = false)
    {
        EnsureConfiguring();
        if (retention < TimeSpan.FromMilliseconds(1) || retention > TimeSpan.FromDays(3650))
        {
            throw new ArgumentOutOfRangeException(nameof(retention));
        }
        _definition.CompletionRetention = retention;
        _definition.AllowKeyReuse = allowKeyReuse;
        return this;
    }

    // TMessage can begin the saga when none is running for its key.
    public SagaRegistration<TSaga, TState> StartsWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, SagaLifecycleRole.Start);
    }

    // TMessage continues a running saga; one that arrives when none is running for its key is logged and ignored.
    public SagaRegistration<TSaga, TState> ContinuesWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, SagaLifecycleRole.Continue);
    }

    // TMessage completes a running saga after its handler returns successfully.
    public SagaRegistration<TSaga, TState> EndsWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, SagaLifecycleRole.End);
    }

    // TMessage cancels a running saga after its handler returns successfully.
    public SagaRegistration<TSaga, TState> CancelsWith<TMessage>(Func<TMessage, object> sagaKey) where TMessage : IMessage
    {
        return Map(sagaKey, SagaLifecycleRole.Cancel);
    }

    private SagaRegistration<TSaga, TState> Map<TMessage>(Func<TMessage, object> sagaKey, SagaLifecycleRole role) where TMessage : IMessage
    {
        EnsureConfiguring();
        var messageType = typeof(TMessage);
        if (sagaKey is null)
        {
            throw new ArgumentNullException(nameof(sagaKey));
        }

        if (_definition.IsMapped(messageType))
        {
            throw new InvalidOperationException($"{typeof(TSaga).FullName} already maps {messageType.FullName}. Each message type maps to a saga once, with StartsWith, ContinuesWith, EndsWith or CancelsWith.");
        }

        var supportedRoles = new[]
        {
            (Role: SagaLifecycleRole.Start, Interface: typeof(IStartSagaHandler<,>)),
            (Role: SagaLifecycleRole.Continue, Interface: typeof(IContinueSagaHandler<,>)),
            (Role: SagaLifecycleRole.End, Interface: typeof(IEndSagaHandler<,>)),
            (Role: SagaLifecycleRole.Cancel, Interface: typeof(ICancelSagaHandler<,>))
        };
        var implementedRoles = supportedRoles
            .Where(candidate => candidate.Interface.MakeGenericType(typeof(TState), messageType).IsAssignableFrom(typeof(TSaga)))
            .Select(candidate => candidate.Role)
            .ToArray();

        if (implementedRoles.Length != 1)
        {
            var requiredInterface = InterfaceName(
                supportedRoles.Single(candidate => candidate.Role == role).Interface,
                typeof(TState), messageType);
            var reason = implementedRoles.Length == 0
                ? $"doesn't implement {requiredInterface}."
                : $"implements more than one saga lifecycle interface for {messageType.Name}: {string.Join(", ", implementedRoles)}.";
            throw new InvalidOperationException($"{typeof(TSaga).FullName} maps {messageType.FullName} with {role}, but {reason}");
        }

        if (implementedRoles[0] != role)
        {
            var actualInterface = InterfaceName(
                supportedRoles.Single(candidate => candidate.Role == implementedRoles[0]).Interface,
                typeof(TState), messageType);
            var requiredInterface = InterfaceName(
                supportedRoles.Single(candidate => candidate.Role == role).Interface,
                typeof(TState), messageType);
            throw new InvalidOperationException($"{typeof(TSaga).FullName} maps {messageType.FullName} with {role}, but implements {actualInterface}; implement {requiredInterface}.");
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

        _definition.Map(messageType, message => sagaKey((TMessage)message), role);
        _services.AddTransient(handlerType, adapterType);
        _services.AddTransient<IDuplicateRecovery<TMessage>, SagaMessageRecovery<TSaga, TState, TMessage>>();
        if (role == SagaLifecycleRole.Continue)
        {
            _services.AddSingleton(provider => new SagaDeadlineHandler(() => _definition.Name,
                UnsentMessages.StoredName(messageType), async (deadline, key, token) =>
                {
                    using var independent = OutgoingCaptureScope.Suppress();
                    var metadata = new MessageMetadata(deadline.MessageId, deadline.CorrelationId, deadline.CausationId);
                    using var messageScope = MessageScope.BeginHandling(metadata);
                    await using var scope = provider.CreateAsyncScope();
                    var services = scope.ServiceProvider;
                    var router = services.GetRequiredService<IRoute66Router>();
                    var settings = services.GetRequiredService<SagaSettings>();
                    var message = deadline.Message.Deserialize<TMessage>() ?? throw new JsonException("Invalid saga deadline.");
                    var logger = services.GetService<ILoggerFactory>()?.CreateLogger(SagaRunner.LoggerCategory) ?? NullLogger.Instance;
                    await SagaRunner.RunAsync(services.GetRequiredService<TSaga>(), _definition,
                        services.GetRequiredService<ISagaStateStore>(), router, settings, logger, settings.Metrics,
                        new MessageContext<TMessage>(message, metadata, router), token, deadline, key);
                }));
        }

        return this;
    }

    private static string InterfaceName(Type interfaceType, Type stateType, Type messageType)
    {
        var name = interfaceType.Name.Split('`')[0];
        return $"{name}<{stateType.Name}, {messageType.Name}>";
    }
}
