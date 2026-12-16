using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

/// <summary>Use the session overload for every MongoDB operation that belongs to this handler's transaction.</summary>
public interface IMongoDbOutboxSession
{
    IClientSessionHandle Session { get; }
    IMongoDatabase Database { get; }
}

internal sealed class MongoDbOutboxSession : IMongoDbOutboxSession
{
    private readonly HandlerOutbox _handler;

    public MongoDbOutboxSession(HandlerOutbox handler) => _handler = handler;

    public IClientSessionHandle Session => _handler.Session<IMongoDbOutboxSession>().Session;
    public IMongoDatabase Database => _handler.Session<IMongoDbOutboxSession>().Database;
}
