using Azure.Core;
using Azure.Messaging.ServiceBus.Administration;

namespace Late4dTrain.Route66.DependencyInjection;

// Creates the administration client EnsureCreated() uses; tests replace it with one that doesn't need a namespace.
internal class ServiceBusAdministrationClientFactory
{
    public virtual ServiceBusAdministrationClient Create(string fullyQualifiedNamespace, TokenCredential credential)
        => new(fullyQualifiedNamespace, credential);

    public virtual ServiceBusAdministrationClient Create(string connectionString)
    {
        return new ServiceBusAdministrationClient(connectionString);
    }
}
