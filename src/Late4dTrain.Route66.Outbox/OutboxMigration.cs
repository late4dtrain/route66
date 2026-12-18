using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Routing;

namespace Late4dTrain.Route66.Outbox;

// Bind the conversion to a typed send at registration. Persisted names never select CLR types.
internal sealed class OutboxMigration
{
    internal sealed class ConversionFailure : Exception { }

    private readonly Func<OutboxDispatcher, JsonElement, Func<CancellationToken, Task>> _prepare;

    private OutboxMigration(Type target, Func<OutboxDispatcher, JsonElement, Func<CancellationToken, Task>> prepare)
    {
        Target = target;
        _prepare = prepare;
    }

    public Type Target { get; }

    public static OutboxMigration Event<T>(Func<JsonElement, T>? convert) where T : IEvent =>
        Create(convert, (router, message, token) => router.PublishAsync(message, token));

    public static OutboxMigration Command<T>(Func<JsonElement, T>? convert) where T : ICommand =>
        Create(convert, (router, message, token) => router.SendAsync(message, token));

    private static OutboxMigration Create<T>(Func<JsonElement, T>? convert, Func<Route66Router, T, CancellationToken, Task> send) =>
        new(typeof(T), (dispatcher, data) =>
        {
            var message = convert is null ? dispatcher.ReadSnapshot<T>(data) : convert(data);
            if (message is null) throw new JsonException("The converted outbox message was null.");
            return token => send(dispatcher.Router, message, token);
        });

    public Func<CancellationToken, Task> Prepare(OutboxDispatcher dispatcher, JsonElement data, CancellationToken token)
    {
        try
        {
            return _prepare(dispatcher, data);
        }
        catch (Exception)
        {
            // Converter exceptions may contain customer data. Keep the original snapshot for repair.
            token.ThrowIfCancellationRequested();
            throw new ConversionFailure();
        }
    }
}
