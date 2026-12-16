using Late4dTrain.Route66.Inbox.MongoDb;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbInboxExtensions
{
    /// <summary>Use a transaction-capable deployment. The caller owns the MongoDB client.</summary>
    public static void UseMongoDb(this Route66InboxOptions options, IMongoDatabase database, string collectionName = "route66_inbox")
    {
        options.UseStore(new MongoDbInboxStore(database, collectionName));
        options.Services.AddScoped<IMongoDbInboxSession, MongoDbInboxSession>();
    }
}
