using MongoDB.Driver;

namespace Late4dTrain.Route66.Inbox.MongoDb;

/// <summary>Pass Session to each participating MongoDB operation inside the enrolled handler.</summary>
public interface IMongoDbInboxSession
{
    IClientSessionHandle Session { get; }
    IMongoDatabase Database { get; }
}

internal sealed class MongoDbInboxSession : IMongoDbInboxSession
{
    private readonly IInboxSessionAccessor _accessor;
    public MongoDbInboxSession(IInboxSessionAccessor accessor) => _accessor = accessor;
    public IClientSessionHandle Session => _accessor.GetRequired<IMongoDbInboxSession>().Session;
    public IMongoDatabase Database => _accessor.GetRequired<IMongoDbInboxSession>().Database;
}
