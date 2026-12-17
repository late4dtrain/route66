using Late4dTrain.Route66.Relational;

namespace Late4dTrain.Route66.Outbox.PostgreSql;

public sealed class PostgreSqlOutboxStoreOptions
{
    public string? ConnectionString { get; set; }
    public string Schema { get; set; } = "public";
    public string TableName { get; set; } = "route66_outbox";
    /// <summary>Optional stable database identity for nested calls through connection factories or aliases.</summary>
    public string? ReservationDomain { get; set; }
    public bool EnsureCreated { get; set; }

    internal ReceiptDialect GetNames(string path = "Store") =>
        new(Schema, TableName, path, ConnectionString, ReservationDomain);
}
