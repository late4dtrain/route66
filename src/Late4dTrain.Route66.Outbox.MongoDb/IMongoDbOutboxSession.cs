using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

/// <summary>Use the session overload for every MongoDB operation that belongs to this handler or producer transaction.</summary>
public interface IMongoDbOutboxSession
{
    IClientSessionHandle Session { get; }
    IMongoDatabase Database { get; }
}

internal sealed class MongoDbOutboxSession : IMongoDbOutboxSession
{
    private readonly IOutboxSessionAccessor _accessor;

    public MongoDbOutboxSession(IOutboxSessionAccessor accessor) => _accessor = accessor;

    public IClientSessionHandle Session => _accessor.GetRequired<IMongoDbOutboxSession>().Session;
    public IMongoDatabase Database => _accessor.GetRequired<IMongoDbOutboxSession>().Database;
}
