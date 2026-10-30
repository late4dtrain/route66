namespace Late4dTrain.Route66.Sagas.MongoDb;

public class MongoDbSagaStoreOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "route66";
    public string CollectionName { get; set; } = "route66_sagas";
}
