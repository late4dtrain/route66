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
    private readonly HandlerInbox _handler;
    public MongoDbInboxSession(HandlerInbox handler) => _handler = handler;
    public IClientSessionHandle Session => _handler.Session<IMongoDbInboxSession>().Session;
    public IMongoDatabase Database => _handler.Session<IMongoDbInboxSession>().Database;
}
