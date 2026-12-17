using System;
using System.Text.RegularExpressions;

namespace Late4dTrain.Route66.Sagas.AzureTableStorage;

public class AzureTableSagaStoreOptions
{
    public bool EnsureCreated { get; set; }
    public string ConnectionString { get; set; } = string.Empty;

    // Letters and digits only, starting with a letter, 3 to 63 characters: Azure Table Storage's rules.
    public string TableName { get; set; } = "Route66Sagas";

    internal AzureTableSagaStoreOptions Snapshot(string path)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        if (TableName is null || !Regex.IsMatch(TableName, @"\A[A-Za-z][A-Za-z0-9]{2,62}\z"))
        {
            throw new InvalidOperationException($"{path}:TableName requires 3 to 63 letters or digits, starting with a letter.");
        }

        return (AzureTableSagaStoreOptions)MemberwiseClone();
    }
}
