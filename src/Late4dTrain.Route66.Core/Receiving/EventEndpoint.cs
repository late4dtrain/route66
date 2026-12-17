using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Receiving;

/// <summary>Trusted, provider-local selection for one physical event receiver.</summary>
public sealed class EventEndpoint
{
    private readonly Dictionary<Type, EventContract> _contracts;

    public EventEndpoint(string name, IEnumerable<EventContract>? contracts = null)
    {
        Name = ValidateName(name);
        _contracts = new();
        foreach (var contract in contracts ?? Array.Empty<EventContract>())
        {
            if (!_contracts.TryAdd(contract.Type, contract.Snapshot()))
                throw new InvalidOperationException("Configure each endpoint contract once.");
        }
    }

    public static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name != name.Trim() || name.Any(char.IsControl) ||
            !DeliveryIdentity.IsUnicode(name))
            throw new ArgumentException("Supply a stable endpoint name of 1 to 128 characters.", nameof(name));
        return name;
    }

    public string Name { get; }
    internal EventContract? Contract(Type type) => _contracts.GetValueOrDefault(type);

    public IEnumerable<string> AcceptedNames(Type contract, string primaryName) =>
        new[] { primaryName }.Concat(Contract(contract)?.Aliases ?? Enumerable.Empty<string>());

    public IReadOnlyList<string> Subjects(Type contract) =>
        Contract(contract)?.SubjectNames.ToArray() ?? Array.Empty<string>();

    public IReadOnlyDictionary<string, Type> Bind(IReadOnlyDictionary<string, Type> primaryNames)
    {
        var names = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var pair in primaryNames)
        {
            ReceivableMessages.EnsureEvent(pair.Value);
            foreach (var name in AcceptedNames(pair.Value, pair.Key))
                if (!names.TryAdd(name, pair.Value))
                    throw new InvalidOperationException($"Ambiguous wire name on event endpoint '{Name}'.");
        }
        if (_contracts.Keys.Any(t => !primaryNames.Values.Contains(t)))
            throw new InvalidOperationException($"An event contract is missing from endpoint '{Name}'.");
        return names;
    }
}

/// <summary>Allowlisted wire versions for a single event type. Converters run in order before the serializer.</summary>
public abstract class EventContract
{
    private sealed class Edge
    {
        public string? Next { get; init; }
        public Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? Convert { get; init; }
    }

    private Dictionary<string, Edge> _paths = new(StringComparer.Ordinal);
    private HashSet<string> _schemas = new(StringComparer.Ordinal);
    private HashSet<string> _mediaTypes = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _subjects = new(StringComparer.Ordinal);
    private HashSet<string> _extensions = new(StringComparer.Ordinal);
    private HashSet<string> _propagate = new(StringComparer.Ordinal);
    private List<Func<MessageMetadata, bool>> _filters = new();
    private List<Func<ReadOnlyMemory<byte>, bool>> _dataChecks = new();
    private List<Func<object, bool>> _validators = new();

    internal EventContract(Type type)
    {
        ReceivableMessages.EnsureEvent(type);
        Type = type;
    }

    public Type Type { get; }
    public bool StrictIdentity { get; set; }
    internal IEnumerable<string> Aliases => _paths.Keys;
    internal IEnumerable<string> SubjectNames => _subjects;

    private static string Value(string value) =>
        EventMetadata.Check(value, nameof(value), 1024) ?? throw new ArgumentNullException(nameof(value));

    public void Schema(string identifier) => _schemas.Add(Value(identifier));
    public void MediaType(string mediaType)
    {
        var type = Value(mediaType).Split(';')[0].Trim();
        var parts = type.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrEmpty) || type.Any(char.IsWhiteSpace) || type.Contains('*'))
            throw new ArgumentException("Supply an exact media type.", nameof(mediaType));
        _mediaTypes.Add(type);
    }

    public void Subject(string subject) =>
        _subjects.Add(EventMetadata.Check(subject, nameof(subject), 512) ?? throw new ArgumentNullException(nameof(subject)));
    public void Extension(string name, bool propagate = false)
    {
        EventMetadata.ValidateName(name);
        _extensions.Add(name);
        if (propagate) _propagate.Add(name);
    }

    public void Filter(Func<MessageMetadata, bool> predicate) =>
        _filters.Add(predicate ?? throw new ArgumentNullException(nameof(predicate)));

    public void ValidateData(Func<ReadOnlyMemory<byte>, bool> predicate) =>
        _dataChecks.Add(predicate ?? throw new ArgumentNullException(nameof(predicate)));

    private protected void AddValidator(Func<object, bool> predicate) => _validators.Add(predicate);

    public void Alias(string wireName) => Add(wireName, new Edge());
    public void Convert(string wireName, Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> converter) =>
        Add(wireName, new Edge { Convert = converter ?? throw new ArgumentNullException(nameof(converter)) });
    public void Convert(string wireName, string nextAlias, Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> converter) =>
        Add(wireName, new Edge { Next = Value(nextAlias), Convert = converter ?? throw new ArgumentNullException(nameof(converter)) });

    private void Add(string wireName, Edge edge)
    {
        if (!_paths.TryAdd(Value(wireName), edge))
            throw new InvalidOperationException("A wire version can have only one conversion path.");
    }

    /// <summary>Validate conversion paths and copy the current allowlists and callbacks.</summary>
    public EventContract Snapshot()
    {
        foreach (var start in _paths.Keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (string? name = start; name is not null;)
            {
                if (!seen.Add(name) || !_paths.TryGetValue(name, out var edge))
                    throw new InvalidOperationException("Every conversion path must terminate at the selected event contract.");
                name = edge.Next;
            }
        }
        var copy = (EventContract)MemberwiseClone();
        copy._paths = new(_paths, StringComparer.Ordinal);
        copy._schemas = new(_schemas, StringComparer.Ordinal);
        copy._subjects = new(_subjects, StringComparer.Ordinal);
        copy._mediaTypes = new(_mediaTypes, StringComparer.OrdinalIgnoreCase);
        copy._extensions = new(_extensions, StringComparer.Ordinal);
        copy._propagate = new(_propagate, StringComparer.Ordinal);
        copy._filters = new(_filters);
        copy._dataChecks = new(_dataChecks);
        copy._validators = new(_validators);
        return copy;
    }

    internal bool Accepts(MessageEnvelope input) =>
        (!StrictIdentity || !input.UsedNativeMessageId && !string.IsNullOrWhiteSpace(input.Id) && !string.IsNullOrWhiteSpace(input.Source)) &&
        (_schemas.Count == 0 || input.Event.Schema is { } schema && _schemas.Contains(schema));

    internal bool? AcceptsMedia(string media) =>
        _mediaTypes.Count == 0 ? null : _mediaTypes.Contains(media.Split(';')[0].Trim());

    internal MessageMetadata Metadata(MessageEnvelope input, bool defer, string endpoint) =>
        new(input, defer, endpoint, input.Event.Select(_extensions), input.Event.Select(_propagate).Extensions);

    internal EventMetadata Approved(EventMetadata metadata) => metadata.Select(_extensions);

    internal enum FilterResult { Include, Exclude, Failed }

    internal FilterResult EvaluateFilter(MessageMetadata metadata, CancellationToken token)
    {
        if (_subjects.Count != 0 && (metadata.Event.Subject is not { } subject || !_subjects.Contains(subject)))
            return FilterResult.Exclude;
        try
        {
            foreach (var filter in _filters)
                if (!Invoke(filter, metadata, token)) return FilterResult.Exclude;
            return FilterResult.Include;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return FilterResult.Failed;
        }
    }

    // These synchronous checks have no cancellation contract of their own. Only the
    // receiver can cancel delivery. Never forward exception text from a payload callback.
    private static TResult Invoke<T, TResult>(Func<T, TResult> callback, T value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return callback(value);
        }
        catch (OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new FormatException();
        }
    }

    internal ReadOnlyMemory<byte> Upgrade(MessageEnvelope input, CancellationToken token)
    {
        var data = input.Data;
        for (string? name = input.Type; name is not null && _paths.TryGetValue(name, out var edge); name = edge.Next)
        {
            if (edge.Convert is not null) data = Invoke(edge.Convert, data, token);
        }
        foreach (var check in _dataChecks)
        {
            if (!Invoke(check, data, token)) throw new FormatException();
        }
        return data;
    }

    internal bool Valid(object value, CancellationToken token)
    {
        foreach (var validator in _validators)
            if (!Invoke(validator, value, token)) return false;
        return true;
    }
}

public sealed class EventContract<T> : EventContract where T : IEvent
{
    public EventContract() : base(typeof(T)) { }

    public void Validate(Func<T, bool> predicate)
    {
        if (predicate is null) throw new ArgumentNullException(nameof(predicate));
        AddValidator(value => predicate((T)value));
    }
}
