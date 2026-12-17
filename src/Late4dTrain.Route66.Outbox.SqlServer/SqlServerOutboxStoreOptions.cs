using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.SqlServer;

public sealed class SqlServerOutboxStoreOptions
{
    public string? ConnectionString { get; set; }
    public string Schema { get; set; } = "dbo";
    public string TableName { get; set; } = "route66_outbox";
    public bool EnsureCreated { get; set; }

    internal ReceiptDialect Names => new(Schema, TableName);
}
