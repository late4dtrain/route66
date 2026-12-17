using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Execution;

/// <summary>An adapter with its own commit boundary. An ordinary decorator can wrap it.</summary>
public interface IIndependentHandler { }

/// <summary>Recover previously committed work by identity alone, in registration order.</summary>
public interface IDuplicateRecovery<T> where T : IMessage
{
    Task RecoverAsync(DeliveryInfo delivery, CancellationToken token);
}

public enum HandlerOperation { Command, Event, Query }

/// <summary>Original mapped delivery shared by the sequential attempts of a single dispatch.</summary>
public sealed class DeliveryInfo
{
    private Dictionary<(object Owner, Type State), object>? _state;

    public DeliveryInfo(Type contract, HandlerOperation operation, MessageMetadata metadata)
    {
        Contract = contract ?? throw new ArgumentNullException(nameof(contract));
        Operation = operation;
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
    }

    public Type Contract { get; }
    public HandlerOperation Operation { get; }
    public MessageMetadata Metadata { get; }
    public static DeliveryInfo? Current => MessageScope.Current?.Delivery;

    /// <summary>Use a stable owner across attempts. State is never shared with a new delivery.</summary>
    public T GetOrCreateState<T>(object owner) where T : class, new()
    {
        if (owner is null)
        {
            throw new ArgumentNullException(nameof(owner));
        }

        _state ??= new();
        var key = (owner, typeof(T));
        if (!_state.TryGetValue(key, out var value))
        {
            _state.Add(key, value = new T());
        }

        return (T)value;
    }
}
