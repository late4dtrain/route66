using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.PostgreSql;

public sealed class PostgreSqlOutboxStoreOptions
{
    public string? ConnectionString { get; set; }
    public string Schema { get; set; } = "public";
    public string TableName { get; set; } = "route66_outbox";
    public bool EnsureCreated { get; set; }

    internal ReceiptDialect Names => new(Schema, TableName);
}
