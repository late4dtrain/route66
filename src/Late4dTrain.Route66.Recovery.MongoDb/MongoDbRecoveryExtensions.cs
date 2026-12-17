using Late4dTrain.Route66.Recovery.MongoDb;
using MongoDB.Driver;

namespace Late4dTrain.Route66.DependencyInjection;

public static class MongoDbRecoveryExtensions
{
    public static void UseMongoDbStore(this Route66RecoveryOptions options, IMongoDatabase database, string collectionName = "route66_recovery") =>
        options.UseStore(new MongoDbRecoveryStore(database, collectionName));
}
