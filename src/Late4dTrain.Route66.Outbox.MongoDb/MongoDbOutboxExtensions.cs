using Late4dTrain.Route66.Outbox.MongoDb;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbOutboxExtensions
{
    /// <summary>Enlist handler writes and outbox receipts in one MongoDB transaction. The caller owns the client.</summary>
    public static void UseMongoDb(this Route66OutboxOptions options, IMongoDatabase database, string collectionName = "route66_outbox")
    {
        options.UseStore(new MongoDbOutboxStore(database, collectionName));
        options.Services.AddScoped<IMongoDbOutboxSession, MongoDbOutboxSession>();
    }
}
