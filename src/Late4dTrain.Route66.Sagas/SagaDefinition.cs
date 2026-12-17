using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace Late4dTrain.Route66.Sagas;

// How one saga type is stored and each message's lifecycle role and key. Built by its registration.
internal class SagaDefinition<TSaga, TState>
    where TSaga : class
    where TState : class, new()
{
    private readonly Dictionary<Type, SagaMessageMapping> _mappings = new();
    private readonly List<Func<JsonElement, JsonElement>> _migrations = new();

    public SagaDefinition(string name)
    {
        Name = name;
    }

    // The saga's name in the store. Defaults to the saga class's full name.
    public string Name { get; set; }
    public string? Endpoint { get; set; }
    public int StateVersion => _migrations.Count + 1;

    public void MigrateState(int fromVersion, Func<JsonElement, JsonElement> migrate)
    {
        if (fromVersion != StateVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(fromVersion), "Register each version once in sequence, starting at 1.");
        }
        _migrations.Add(migrate ?? throw new ArgumentNullException(nameof(migrate)));
    }

    // Always work from the last committed snapshot. A failed callback or conditional
    // update leaves the original state and schema version available for the next attempt.
    public TState ReadState(string json, int version, CancellationToken token)
    {
        if (version < 1 || version > StateVersion)
        {
            throw new InvalidOperationException($"Unsupported state version for saga '{Name}'.");
        }
        if (version == StateVersion)
        {
            return JsonSerializer.Deserialize<TState>(json) ?? new TState();
        }

        var state = JsonSerializer.Deserialize<JsonElement>(json);
        while (version < StateVersion)
        {
            state = SagaContracts.Upgrade(state, _migrations[version - 1], token);
            if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                throw new JsonException("A saga migration returned no state.");
            }
            version++;
        }
        return state.Deserialize<TState>() ?? throw new JsonException("Invalid upgraded saga state.");
    }

    public SagaKeyFormat KeyFormat { get; set; } = SagaKeyFormat.Default;
    public SagaMissingState MissingState { get; set; }
    public TimeSpan? CompletionRetention { get; set; }
    public bool AllowKeyReuse { get; set; }

    public bool HasStartingMessage { get; private set; }

    public IEnumerable<Type> MessageTypes => _mappings.Keys;
    public IReadOnlyDictionary<Type, SagaMessageMapping> Mappings => _mappings;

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
