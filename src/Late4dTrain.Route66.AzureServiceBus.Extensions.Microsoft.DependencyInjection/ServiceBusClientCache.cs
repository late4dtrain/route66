using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;

namespace Late4dTrain.Route66.DependencyInjection;

// One ServiceBusClient (one AMQP connection) per connection string, owned by the container.
// Disposing a client also cleans up the senders created from it.
internal class ServiceBusClientCache : IAsyncDisposable, IDisposable
{
    private readonly Dictionary<string, ServiceBusClient> _clients = new();

    public ServiceBusSender CreateSender(string connectionString, string queueOrTopicName, string identifier)
    {
        lock (_clients)
        {
            if (!_clients.TryGetValue(connectionString, out var client))
            {
                client = new ServiceBusClient(connectionString);
                _clients.Add(connectionString, client);
            }

            return client.CreateSender(queueOrTopicName, new ServiceBusSenderOptions
            {
                Identifier = identifier
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        ServiceBusClient[] clients;
        lock (_clients)
        {
            clients = new ServiceBusClient[_clients.Count];
            _clients.Values.CopyTo(clients, 0);
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            await client.DisposeAsync();
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
