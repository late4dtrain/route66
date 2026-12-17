using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

// One provider-owned client and reply cache per data-plane registration. Plain connection strings
// retain value-based sharing. Distinct credentials and client configuration never share cached replies.
internal class ServiceBusClientCache : IAsyncDisposable, IDisposable
{
    private readonly IServiceProvider _provider;
    private readonly Dictionary<object, ServiceBusClient> _clients = new();
    private readonly Dictionary<(object Client, string QueueName), ServiceBusSender> _answerSenders = new();
    private readonly Dictionary<(object Client, string QueueName), ServiceBusAnswerReceiver> _answerReceivers = new();

    public ServiceBusClientCache(IServiceProvider provider) => _provider = provider;

    public ServiceBusSender CreateSender(Route66AzureServiceBusOptions registration, string queueOrTopicName, string identifier)
    {
        return GetClient(registration).CreateSender(queueOrTopicName, new ServiceBusSenderOptions
        {
            Identifier = identifier
        });
    }

    // subscriptionName is null for a queue. The processor settles messages itself, so it doesn't complete them automatically.
    public ServiceBusProcessor CreateProcessor(Route66AzureServiceBusOptions registration, string queueOrTopicName, string? subscriptionName, int maxConcurrentMessages)
    {
        var processorOptions = new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = maxConcurrentMessages
        };

        var client = GetClient(registration);

        return subscriptionName is null
            ? client.CreateProcessor(queueOrTopicName, processorOptions)
            : client.CreateProcessor(queueOrTopicName, subscriptionName, processorOptions);
    }

    // Session IDs are chosen by event publishers. Each session has exactly one active handler.
    public ServiceBusSessionProcessor CreateEventSessionProcessor(Route66AzureServiceBusOptions registration, string queueOrTopicName,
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
        var client = GetClient(registration);
        return subscriptionName is null
            ? client.CreateSessionProcessor(queueOrTopicName, options)
            : client.CreateSessionProcessor(queueOrTopicName, subscriptionName, options);
    }

    // One per answer queue, shared by every answer sent there.
    public ServiceBusSender GetAnswerSender(Route66AzureServiceBusOptions registration, string queueName)
    {
        lock (_answerSenders)
        {
            if (!_answerSenders.TryGetValue((registration.ClientKey, queueName), out var sender))
            {
                sender = CreateSender(registration, queueName, "answers");
                _answerSenders.Add((registration.ClientKey, queueName), sender);
            }

            return sender;
        }
    }

    // One per answer queue, receiving a session of its own, shared by every query route that names the queue.
    public ServiceBusAnswerReceiver GetAnswerReceiver(Route66AzureServiceBusOptions registration, string queueName, ILoggerFactory? loggerFactory, Route66Metrics metrics)
    {
        lock (_answerReceivers)
        {
            if (!_answerReceivers.TryGetValue((registration.ClientKey, queueName), out var answerReceiver))
            {
                var sessionId = Guid.NewGuid().ToString("N");
                var processor = GetClient(registration).CreateSessionProcessor(queueName, new ServiceBusSessionProcessorOptions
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
                _answerReceivers.Add((registration.ClientKey, queueName), answerReceiver);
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

    internal ServiceBusClient GetClient(Route66AzureServiceBusOptions registration)
    {
        lock (_clients)
        {
            if (!_clients.TryGetValue(registration.ClientKey, out var client))
            {
                var options = new ServiceBusClientOptions();
                registration.ConfigureClient?.Invoke(options);
                client = registration.Credential is null
                    ? new ServiceBusClient(registration.ConnectionString, options)
                    : new ServiceBusClient(registration.Namespace!, registration.Credential(_provider) ??
                        throw new InvalidOperationException("The Service Bus credential factory returned null."), options);
                _clients.Add(registration.ClientKey, client);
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
