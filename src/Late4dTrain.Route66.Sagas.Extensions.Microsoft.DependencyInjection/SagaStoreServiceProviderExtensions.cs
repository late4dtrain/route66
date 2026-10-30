using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

public static class SagaStoreServiceProviderExtensions
{
    // Creates the saga store's table, collection or indexes if they don't exist: what EnsureCreated() does at startup, for
    // applications without the Generic Host, and for tests.
    public static Task EnsureSagaStoreCreatedAsync(this IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        var store = serviceProvider.GetRequiredService<ISagaStateStore>();
        if (store is not ISagaStoreSchema schema)
        {
            throw new InvalidOperationException($"The saga store {store.GetType().FullName} can't create its own schema: it doesn't implement ISagaStoreSchema. Create what it needs yourself, or don't call EnsureCreated().");
        }

        return schema.EnsureCreatedAsync(cancellationToken);
    }
}
