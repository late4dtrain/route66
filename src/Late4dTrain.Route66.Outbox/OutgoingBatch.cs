using System.Text.Json;
using System.Text.Json.Serialization;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

// The record is independent of the transport. Dispatch uses the registered contract and the
// route's normal serializer. The immutable JSON snapshot captures the value at Send/Publish.
internal sealed class StoredMessage
{
    public string Kind { get; set; } = string.Empty;
    public string Contract { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? CausationId { get; set; }
    [JsonRequired]
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? OccurredAt { get; set; }
    public string? Subject { get; set; }
    public string? Schema { get; set; }
    public IReadOnlyDictionary<string, string>? Extensions { get; set; }
    public string? StreamKey { get; set; }
    public long? Sequence { get; set; }
    public JsonElement Data { get; set; }

    // A missing occurrence in an older snapshot must stay unknown, including on a scheduled send.
    public MessageMetadata RestoreMetadata() => MessageMetadata.FromSnapshot(Id, CorrelationId, CausationId,
        new EventMetadata(OccurredAt, Subject, Schema, Extensions, StreamKey, Sequence));
}

internal sealed class OutgoingBatch : IOutgoingMessageCapture, IOutboxWriter
{
    private readonly List<StoredMessage> _messages = new();
    private readonly List<string> _ids = new();
    private readonly HashSet<string> _seenIds = new(StringComparer.Ordinal);
    private readonly List<OutboxSchedule> _schedules = new();
    private readonly Dictionary<string, string> _scheduledIds = new();
    private readonly OutboxDispatcher _dispatcher;
    private IOutboxTransaction? _transaction;
    private OutgoingCaptureScope? _scope;
    private bool _closed;

    public OutgoingBatch(OutboxDispatcher dispatcher, IOutboxTransaction transaction)
    {
        _dispatcher = dispatcher;
        _transaction = transaction;
    }

    public string Generation { get; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<OutboxSchedule> Schedules => _schedules;
    public string[] MessageIds => _ids.ToArray();

    public void Open() => _scope = OutgoingCaptureScope.Enter(_dispatcher.Router, this);

    private IOutboxTransaction Active => _scope?.IsCurrent == true && _transaction is { } active
        ? active : throw new InvalidOperationException("The outbox is closed or outside its callback.");

    public T GetRequired<T>() where T : class
    {
        // Provider sessions expose enlisted business operations. The reservation's
        // commit and disposal belong to the runtime, even for a borrowed session.
        if (Active is T session && !typeof(T).IsAssignableFrom(typeof(IOutboxTransaction)))
        {
            return session;
        }
        throw new InvalidOperationException($"No active {typeof(T).Name} for this outbox store.");
    }

    public void Send<T>(T message, CancellationToken token) where T : ICommand => Enqueue(message, "command", token);
    public void Publish<T>(T message, CancellationToken token) where T : IEvent => Enqueue(message, "event", token);

    public Task SendAsync<T>(T message, CancellationToken cancellationToken = default) where T : ICommand
    {
        Send(message, cancellationToken);
        return Task.CompletedTask;
    }

    public Task PublishAsync<T>(T message, CancellationToken cancellationToken = default, DateTimeOffset? occurredAt = null) where T : IEvent
    {
        Enqueue(message, "event", cancellationToken, occurredAt: occurredAt);
        return Task.CompletedTask;
    }

    public Task<OutboxScheduleHandle> ScheduleSendAsync<T>(T message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where T : ICommand => Task.FromResult(Enqueue(message, "command", cancellationToken, deliverAt)!);

    public Task<OutboxScheduleHandle> ScheduleSendAsync<T>(T message, TimeSpan delay, CancellationToken cancellationToken = default)
        where T : ICommand => ScheduleSendAsync(message, After(delay), cancellationToken);

    public Task<OutboxScheduleHandle> SchedulePublishAsync<T>(T message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default,
        DateTimeOffset? occurredAt = null) where T : IEvent => Task.FromResult(Enqueue(message, "event", cancellationToken, deliverAt, occurredAt)!);

    public Task<OutboxScheduleHandle> SchedulePublishAsync<T>(T message, TimeSpan delay, CancellationToken cancellationToken = default,
        DateTimeOffset? occurredAt = null) where T : IEvent => SchedulePublishAsync(message, After(delay), cancellationToken, occurredAt);

    private DateTimeOffset After(TimeSpan delay) => delay < TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(delay))
        : _dispatcher.Clock.GetUtcNow().Add(delay);

    public Task<bool> CancelAsync(OutboxScheduleHandle handle, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (handle is null)
        {
            throw new ArgumentNullException(nameof(handle));
        }
        lock (_messages)
        {
            var transaction = Active;
            var index = _schedules.FindIndex(s => s.Id == handle.Id);
            if (index >= 0)
            {
                if (_schedules[index].DueAt <= _dispatcher.Clock.GetUtcNow())
                {
                    return Task.FromResult(false);
                }
                _schedules.RemoveAt(index);
                var messageId = _scheduledIds[handle.Id];
                _ids.Remove(messageId);
                _seenIds.Remove(messageId);
                _scheduledIds.Remove(handle.Id);
                return Task.FromResult(true);
            }
            return transaction.CancelAsync(handle.Id, cancellationToken);
        }
    }

    private OutboxScheduleHandle? Enqueue<TMessage>(TMessage message, string kind, CancellationToken token,
        DateTimeOffset? dueAt = null, DateTimeOffset? occurredAt = null) where TMessage : IMessage
    {
        token.ThrowIfCancellationRequested();
        _ = Active;
        if (dueAt > DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()))
        {
            throw new ArgumentOutOfRangeException(nameof(dueAt), "The scheduled time would overflow when rounded up to a millisecond.");
        }
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var metadata = MessageMetadata.ForNewMessage();
        // Reserve across immediate and scheduled messages before invoking user serialization code.
        lock (_messages)
        {
            if (_closed) throw new InvalidOperationException("The handler's outbox is closed. Await all sends before completing the handler.");
            if (!_seenIds.Add(metadata.MessageId))
                throw new InvalidOperationException("Each outgoing message in an outbox transaction must have a distinct ID.");
        }

        try
        {
            return Capture(message, kind, token, dueAt, occurredAt, metadata);
        }
        catch
        {
            lock (_messages) _seenIds.Remove(metadata.MessageId);
            throw;
        }
    }

    private OutboxScheduleHandle? Capture<TMessage>(TMessage message, string kind, CancellationToken token,
        DateTimeOffset? dueAt, DateTimeOffset? occurredAt, MessageMetadata metadata) where TMessage : IMessage
    {
        var snapshot = new StoredMessage
        {
            Kind = kind,
            Contract = _dispatcher.ValidateRoute(kind, typeof(TMessage)),
            Id = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId,
            CreatedAt = _dispatcher.Clock.GetUtcNow(),
            OccurredAt = (occurredAt ?? metadata.Event.OccurredAt)?.ToUniversalTime(),
            Subject = metadata.Event.Subject,
            Schema = metadata.Event.Schema,
            Extensions = metadata.Event.Extensions,
            StreamKey = metadata.Event.StreamKey,
            Sequence = metadata.Event.Sequence,
            Data = JsonSerializer.SerializeToElement(message, _dispatcher.Settings.Json)
        };
        if (snapshot.Data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new JsonException("The message snapshot was null.");
        }

        // A contract can serialize successfully but have no usable constructor or reader.
        // Check the replay path while the business transaction can still roll back.
        _ = _dispatcher.ReadSnapshot<TMessage>(snapshot.Data);
        var scheduledPayload = dueAt.HasValue ? JsonSerializer.Serialize(new[] { snapshot }) : null;
        token.ThrowIfCancellationRequested();
        lock (_messages)
        {
            if (_closed)
            {
                throw new InvalidOperationException("The handler's outbox is closed. Await all sends before completing the handler.");
            }

            _ids.Add(snapshot.Id);
            if (dueAt is { } due)
            {
                var id = DeliveryIdentity.ConsumerKey($"schedule:v1:{Generation}:{Guid.NewGuid():N}");
                _scheduledIds.Add(id, snapshot.Id);
                _schedules.Add(new OutboxSchedule(id, scheduledPayload!, due));
                return new OutboxScheduleHandle(id);
            }
            _messages.Add(snapshot);
            return null;
        }
    }

    public void Close()
    {
        lock (_messages)
        {
            _closed = true;
            _scope?.Dispose();
            _scope = null;
            _transaction = null;
        }
    }

    public string? Serialize() => _messages.Count == 0 ? null : JsonSerializer.Serialize(_messages);
}
