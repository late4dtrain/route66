using System.Text;
using MongoDB.Driver;

namespace Late4dTrain.Route66.Outbox.MongoDb;

public sealed class MongoDbOutboxStoreOptions
{
    /// <summary>Optional stable database identity for nested calls through connection factories or aliases.</summary>
    public string? ReservationDomain { get; set; }
    public bool EnsureCreated { get; set; }
    public string ConnectionString { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = "route66";
    public string CollectionName { get; set; } = "route66_outbox";

    internal MongoDbOutboxStoreOptions Snapshot(string? database, string path)
    {
        if (ReservationDomain is not null && string.IsNullOrWhiteSpace(ReservationDomain))
        {
            throw new ArgumentException($"{path}:ReservationDomain cannot be blank.");
        }

        if (database is null && string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        if (database is not null && (!string.IsNullOrEmpty(ConnectionString) || DatabaseName != database))
        {
            throw new InvalidOperationException($"A supplied database fixes {path}:DatabaseName and excludes {path}:ConnectionString.");
        }

        if (string.IsNullOrWhiteSpace(DatabaseName) || DatabaseName.Any(char.IsControl)
            || DatabaseName.IndexOfAny("/\\.\"$*<>:|? ".ToCharArray()) >= 0 || Encoding.UTF8.GetByteCount(DatabaseName) >= 64)
        {
            throw new InvalidOperationException($"{path}:DatabaseName is not a valid MongoDB database name.");
        }

        if (string.IsNullOrWhiteSpace(CollectionName) || CollectionName.Contains('$') || CollectionName.Any(char.IsControl)
            || CollectionName.StartsWith("system.", StringComparison.Ordinal)
            || Encoding.UTF8.GetByteCount(DatabaseName + "." + CollectionName) > 255)
        {
            throw new InvalidOperationException($"{path}:CollectionName is not a valid MongoDB collection name.");
        }

        if (database is null)
        {
            try
            {
                _ = new MongoUrl(ConnectionString);
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException or MongoConfigurationException)
            {
                // Driver errors can contain credentials. Report only the configuration path.
                throw new ArgumentException($"Invalid {path}:ConnectionString.");
            }
        }

        return (MongoDbOutboxStoreOptions)MemberwiseClone();
    }
}
