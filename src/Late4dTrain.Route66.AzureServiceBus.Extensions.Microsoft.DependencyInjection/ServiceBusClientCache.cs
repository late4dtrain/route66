using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

// One ServiceBusClient (one AMQP connection) per connection string, owned by the container, with the senders answers go
// out through and the receivers answers come back to. Disposing a client also cleans up the senders created from it.
internal class ServiceBusClientCache : IAsyncDisposable, IDisposable
{
    private readonly Dictionary<string, ServiceBusClient> _clients = new();
    private readonly Dictionary<(string ConnectionString, string QueueName), ServiceBusSender> _answerSenders = new();
    private readonly Dictionary<(string ConnectionString, string QueueName), ServiceBusAnswerReceiver> _answerReceivers = new();

    public ServiceBusSender CreateSender(string connectionString, string queueOrTopicName, string identifier)
    {
        return GetClient(connectionString).CreateSender(queueOrTopicName, new ServiceBusSenderOptions
        {
            Identifier = identifier
        });
    }

    // subscriptionName is null for a queue. The processor settles messages itself, so it doesn't complete them automatically.
    public ServiceBusProcessor CreateProcessor(string connectionString, string queueOrTopicName, string? subscriptionName, int maxConcurrentMessages)
    {
        var processorOptions = new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = maxConcurrentMessages
        };

        var client = GetClient(connectionString);

        return subscriptionName is null
            ? client.CreateProcessor(queueOrTopicName, processorOptions)
            : client.CreateProcessor(queueOrTopicName, subscriptionName, processorOptions);
    }

    // Session IDs are chosen by event publishers. Each session has exactly one active handler.
    public ServiceBusSessionProcessor CreateEventSessionProcessor(string connectionString, string queueOrTopicName,
        string? subscriptionName, int maxConcurrentMessages)
    {
        var options = new ServiceBusSessionProcessorOptions
        {
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
            AutoCompleteMessages = false,
            MaxConcurrentSessions = maxConcurrentMessages,
            MaxConcurrentCallsPerSession = 1,
            MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(5)
        };
        var client = GetClient(connectionString);
        return subscriptionName is null
            ? client.CreateSessionProcessor(queueOrTopicName, options)
            : client.CreateSessionProcessor(queueOrTopicName, subscriptionName, options);
    }

    // One per answer queue, shared by every answer sent there.
    public ServiceBusSender GetAnswerSender(string connectionString, string queueName)
    {
        lock (_answerSenders)
        {
            if (!_answerSenders.TryGetValue((connectionString, queueName), out var sender))
            {
                sender = CreateSender(connectionString, queueName, "answers");
                _answerSenders.Add((connectionString, queueName), sender);
            }

            return sender;
        }
    }

    // One per answer queue, receiving a session of its own, shared by every query route that names the queue.
    public ServiceBusAnswerReceiver GetAnswerReceiver(string connectionString, string queueName, ILoggerFactory? loggerFactory, Route66Metrics metrics)
    {
        lock (_answerReceivers)
        {
            if (!_answerReceivers.TryGetValue((connectionString, queueName), out var answerReceiver))
            {
                var sessionId = Guid.NewGuid().ToString("N");
                var processor = GetClient(connectionString).CreateSessionProcessor(queueName, new ServiceBusSessionProcessorOptions
                {
                    ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete,
                    MaxConcurrentSessions = 1,
                    SessionIds = { sessionId }
                });

                answerReceiver = new ServiceBusAnswerReceiver(
                    processor,
                    sessionId,
                    new PendingQueries(loggerFactory?.CreateLogger<PendingQueries>(), metrics),
                    loggerFactory?.CreateLogger<ServiceBusAnswerReceiver>());
                _answerReceivers.Add((connectionString, queueName), answerReceiver);
            }

            return answerReceiver;
        }
    }

    public async ValueTask DisposeAsync()
    {
        ServiceBusAnswerReceiver[] answerReceivers;
        lock (_answerReceivers)
        {
            answerReceivers = new ServiceBusAnswerReceiver[_answerReceivers.Count];
            _answerReceivers.Values.CopyTo(answerReceivers, 0);
            _answerReceivers.Clear();
        }

        foreach (var answerReceiver in answerReceivers)
        {
            await answerReceiver.DisposeAsync();
        }

        lock (_answerSenders)
        {
            _answerSenders.Clear();
        }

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

    internal ServiceBusClient GetClient(string connectionString)
    {
        lock (_clients)
        {
            if (!_clients.TryGetValue(connectionString, out var client))
            {
                client = new ServiceBusClient(connectionString);
                _clients.Add(connectionString, client);
            }

            return client;
        }
    }

    // Lets the container be disposed synchronously too; it throws for services that only implement IAsyncDisposable.
    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
