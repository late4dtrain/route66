namespace Late4dTrain.Route66.Sagas.AzureTableStorage;

public class AzureTableSagaStoreOptions
{
    public string ConnectionString { get; set; } = string.Empty;

    // Letters and digits only, starting with a letter, 3 to 63 characters: Azure Table Storage's rules.
    public string TableName { get; set; } = "Route66Sagas";
}
