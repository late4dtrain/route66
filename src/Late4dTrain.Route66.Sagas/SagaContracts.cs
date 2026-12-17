using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;

namespace Late4dTrain.Route66.Sagas;

// The old CLR format and new wire format have separate namespaces. An alias points
// directly at a registered type, so a message can never select a chain of converters.
internal sealed class SagaContractAlias
{
    public SagaContractAlias(int version, string kind, string name, Type target, Func<JsonElement, object?>? convert)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
        {
            throw new ArgumentException("Supply a saved contract name.", nameof(name));
        }
        Key = (version, kind, version == 0 ? UnsentMessages.ReplayName(name) : name);
        Target = target;
        Convert = convert;
    }

    public (int Version, string Kind, string Name) Key { get; }
    public Type Target { get; }
    public Func<JsonElement, object?>? Convert { get; }
}

internal sealed class SagaContracts
{
    private readonly Dictionary<(int Version, string Kind, string Name), SagaContractAlias> _aliases = new();
    private MessageTypeNames Names { get; }

    public SagaContracts(MessageTypeNames? names = null) => Names = names ?? new MessageTypeNames();

    // Direct routes are keyed by CLR type. Before saving a wire name, ensure the
    // same kind of replay can resolve that name back to just the selected type.
    public string CurrentName(Type type, IEnumerable<Type> candidates)
    {
        var name = Names.GetDeclaredName(type);
        if (candidates.Any(other => other != type && Matches(other, 1, name)))
        {
            throw new InvalidOperationException($"The saved saga contract '{name}' has more than one replay path.");
        }
        return Names.Get(type);
    }

    public void Add(SagaContractAlias alias, IOutgoingRouteCatalog? routes, IEnumerable<SagaDeadlineHandler> deadlines)
    {
        var (version, kind, name) = alias.Key;
        var outgoing = kind == "command" ? routes?.CommandTypes : routes?.EventTypes;
        var available = (outgoing ?? Enumerable.Empty<Type>())
            .Concat(deadlines.Select(h => h.Contract).Where(type => Kind(type) == kind)).Distinct().ToArray();
        if (!available.Contains(alias.Target))
        {
            throw new InvalidOperationException($"Register the target {kind} route or continuation for the saved saga contract.");
        }
        if (available.Any(type => Matches(type, version, name)) || !_aliases.TryAdd(alias.Key, alias))
        {
            throw new InvalidOperationException("A saved saga contract has more than one replay path.");
        }
    }

    public (Type Type, Func<JsonElement, object?>? Convert) Resolve(UnsentMessage message, IOutgoingRouteCatalog routes)
    {
        var name = Key(message.Version, message.Type);
        var types = message.Kind == "command" ? routes.CommandTypes : routes.EventTypes;
        _aliases.TryGetValue((message.Version, message.Kind, name), out var alias);
        var type = types.SingleOrDefault(candidate => alias is null
            ? Matches(candidate, message.Version, name)
            : candidate == alias.Target);
        if (type is null)
        {
            throw new InvalidOperationException($"Missing {message.Kind} route for saved saga message.");
        }
        return (type, alias?.Convert);
    }

    public (SagaDeadlineHandler Handler, Func<JsonElement, object?>? Convert) Resolve(
        string sagaName, SagaDeadline deadline, IEnumerable<SagaDeadlineHandler> handlers)
    {
        var name = Key(deadline.Version, deadline.Contract);
        Func<JsonElement, object?>? convert = null;
        var handler = handlers.Where(h => h.SagaName == sagaName).SingleOrDefault(h =>
        {
            var kind = Kind(h.Contract);
            if (deadline.Version == 1 && deadline.Kind != kind) return false;
            if (!_aliases.TryGetValue((deadline.Version, kind, name), out var alias))
            {
                return Matches(h.Contract, deadline.Version, name);
            }
            if (h.Contract != alias.Target) return false;
            convert = alias.Convert;
            return true;
        }) ?? throw new InvalidOperationException("The stored deadline has no registered continuation.");
        return (handler, convert);
    }

    public static string Kind(Type type) => typeof(ICommand).IsAssignableFrom(type) ? "command" : "event";

    private static string Key(int version, string name) => version switch
    {
        0 => UnsentMessages.ReplayName(name),
        1 => name,
        _ => throw new JsonException("Unknown saga contract format.")
    };

    private bool Matches(Type type, int version, string name)
    {
        if (version == 0)
        {
            return UnsentMessages.ReplayName(UnsentMessages.StoredName(type)) == name;
        }
        var current = Names.GetDeclaredName(type);
        // A default closed generic wire name includes the argument assembly versions.
        // Only relax those version numbers for types using that default CLR convention.
        return current == name || (type.IsGenericType && current == type.FullName && name.Contains("[[") && name.Contains("]]") &&
            UnsentMessages.ReplayName(current) == UnsentMessages.ReplayName(name));
    }

    public static T Materialize<T>(JsonElement data, Func<JsonElement, object?>? convert, CancellationToken token)
    {
        return (convert is null ? data.Deserialize<T>() : Upgrade(data, convert, token)) is T result
            ? result
            : throw new JsonException("A saved saga message did not produce its registered type.");
    }

    // Both the resend worker and the lifecycle runner log failures. A converter
    // exception can include the entire saved message or workflow state.
    public static T Upgrade<T>(JsonElement data, Func<JsonElement, T> convert, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        T result;
        try
        {
            result = convert(data);
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new JsonException("The saved saga data could not be converted.");
        }
        token.ThrowIfCancellationRequested();
        return result;
    }
}
