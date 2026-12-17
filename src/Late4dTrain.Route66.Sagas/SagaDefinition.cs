using System;
using System.Collections.Generic;

namespace Late4dTrain.Route66.Sagas;

// How one saga type is stored and each message's lifecycle role and key. Built by its registration.
internal class SagaDefinition<TSaga, TState>
    where TSaga : class
    where TState : class, new()
{
    private readonly Dictionary<Type, SagaMessageMapping> _mappings = new();

    public SagaDefinition(string name)
    {
        Name = name;
    }

    // The saga's name in the store. Defaults to the saga class's full name.
    public string Name { get; set; }

    public SagaKeyFormat KeyFormat { get; set; } = SagaKeyFormat.Default;
    public SagaMissingState MissingState { get; set; }
    public TimeSpan? CompletionRetention { get; set; }
    public bool AllowKeyReuse { get; set; }

    public bool HasStartingMessage { get; private set; }

    public IEnumerable<Type> MessageTypes => _mappings.Keys;

    public bool IsMapped(Type messageType) => _mappings.ContainsKey(messageType);

    public void Map(Type messageType, Func<object, object> keyOf, SagaLifecycleRole role)
    {
        if (_mappings.ContainsKey(messageType))
        {
            throw new InvalidOperationException($"{typeof(TSaga).FullName} already maps {messageType.FullName}. Each message type maps to a saga once, with StartsWith, ContinuesWith, EndsWith or CancelsWith.");
        }

        _mappings.Add(messageType, new SagaMessageMapping(message => FormatKey(keyOf(message)), role));
        HasStartingMessage |= role == SagaLifecycleRole.Start;
    }

    public SagaMessageMapping MappingFor(Type messageType)
    {
        return _mappings[messageType];
    }

    // Read the final convention even when UseKeyFormat follows the mappings.
    private string FormatKey(object key) => KeyFormat.Format(key ??
        throw new InvalidOperationException($"A message for {typeof(TSaga).FullName} gave no saga key."));
}

internal class SagaMessageMapping
{
    public SagaMessageMapping(Func<object, string> keyOf, SagaLifecycleRole role)
    {
        KeyOf = keyOf;
        Role = role;
    }

    public Func<object, string> KeyOf { get; }

    public SagaLifecycleRole Role { get; }
}
