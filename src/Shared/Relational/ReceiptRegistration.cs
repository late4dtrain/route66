using System.Data.Common;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.Relational;

internal static class ReceiptRegistration
{
    public static TSettings Bind<TSettings>(IConfiguration? section, string path) where TSettings : class, new()
    {
        if (section is null)
        {
            throw new InvalidOperationException($"{path} requires configuration or an explicit connection.");
        }

        section.EnsureOnlyKnownSettings("ConnectionString", "Schema", "TableName", "EnsureCreated", "ReservationDomain");
        var settings = new TSettings();
        section.Bind(settings);
        return settings;
    }

    // Validate at registration, bind the provider when resolving the store, and open only on first use.
    public static Func<IServiceProvider, Func<DbConnection>> SelectFactory(
        string? connectionString, string path, Func<IServiceProvider, DbConnection>? factory)
    {
        if (factory is null)
        {
            var open = ReceiptDialect.CreateFactory(connectionString, path);
            return _ => open;
        }

        if (connectionString is not null)
        {
            throw new InvalidOperationException($"A connection factory conflicts with {path}:ConnectionString.");
        }

        return provider => () => factory(provider);
    }
}
