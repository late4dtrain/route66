using System;
using System.Collections.Generic;
using System.Globalization;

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

    // Keys are stored as text: a Guid in its usual form, numbers and dates in the invariant culture.
    private static string FormatKey(object key)
    {
        return key switch
        {
            null => throw new InvalidOperationException($"A message for {typeof(TSaga).FullName} gave no saga key."),
            string text => text,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => key.ToString() ?? string.Empty
        };
    }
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
