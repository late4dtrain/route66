using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Late4dTrain.Route66.Messaging;

// Names message types on the wire, in order of preference:
// 1. the type's MessageTypeAttribute, e.g. "com.late4dtrain.dinner.ready.v1";
// 2. with a prefix, the prefix and the class name in snake_case, e.g. "com.late4dtrain.dinner_is_ready";
// 3. otherwise the full .NET name, without the assembly.
// Two types can't share a name, because a consumer couldn't tell them apart.
public class MessageTypeNames
{
    private readonly string? _prefix;
    private readonly ConcurrentDictionary<Type, string> _names = new();
    private readonly ConcurrentDictionary<string, Type> _types = new();

    public MessageTypeNames(string? prefix = null)
    {
        if (prefix is not null && string.IsNullOrWhiteSpace(prefix.TrimEnd('.')))
        {
            throw new ArgumentException("A message type prefix can't be empty.", nameof(prefix));
        }

        _prefix = prefix?.TrimEnd('.');
    }

    public string Get(Type messageType)
    {
        var name = GetDeclaredName(messageType);
        var namedType = _types.GetOrAdd(name, messageType);
        if (namedType != messageType)
        {
            throw new InvalidOperationException(
                $"Message types {namedType.FullName} and {messageType.FullName} are both named \"{name}\". Give one of them its own name with [MessageType].");
        }

        return name;
    }

    /// <summary>Inspect a candidate without reserving its wire name. Use Get for the selected contract.</summary>
    public string GetDeclaredName(Type messageType)
    {
        if (messageType is null) throw new ArgumentNullException(nameof(messageType));
        return _names.GetOrAdd(messageType, CreateName);
    }

    private string CreateName(Type messageType)
    {
        var attributeName = messageType.GetCustomAttribute<MessageTypeAttribute>(inherit: false)?.Name;
        if (attributeName is not null)
        {
            return attributeName;
        }

        if (_prefix is not null)
        {
            return $"{_prefix}.{ToSnakeCase(messageType.Name)}";
        }

        return messageType.FullName ?? messageType.Name;
    }

    // DinnerIsReady -> dinner_is_ready, HTTPRequestSent -> http_request_sent, DinnerIsReadyV2 -> dinner_is_ready_v2.
    // A generic type loses its arity suffix: Envelope`1 -> envelope.
    private static string ToSnakeCase(string typeName)
    {
        var arityIndex = typeName.IndexOf('`');
        var name = arityIndex < 0 ? typeName : typeName.Substring(0, arityIndex);
        var snakeCase = new StringBuilder(name.Length + 8);

        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];
            if (!char.IsUpper(current))
            {
                snakeCase.Append(current);
                continue;
            }

            var startsWord = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                || (char.IsUpper(name[i - 1]) && i + 1 < name.Length && char.IsLower(name[i + 1])));
            if (startsWord)
            {
                snakeCase.Append('_');
            }

            snakeCase.Append(char.ToLowerInvariant(current));
        }

        return snakeCase.ToString();
    }
}
