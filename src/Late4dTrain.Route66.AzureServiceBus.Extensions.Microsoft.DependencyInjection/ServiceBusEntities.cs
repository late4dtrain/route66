using System;
using System.Collections.Generic;
using System.Linq;
using Azure.Core;

namespace Late4dTrain.Route66.DependencyInjection;

// What one UseAzureServiceBus(…).EnsureCreated() creates: every queue and topic its routes send, publish or query to or
// receive from, every subscription it receives from, with the message types received there, and its answer queue.
internal class ServiceBusEntities
{
    public ServiceBusEntities(Route66AzureServiceBusOptions options, Func<IServiceProvider, TokenCredential>? credentialFactory = null)
    {
        ConnectionString = options.ConnectionString;
        Namespace = options.Namespace;
        CredentialFactory = credentialFactory;

        QueueNames = options.CommandRoutes.Select(route => route.QueueName)
            .Concat(options.QueryRoutes.Select(route => route.QueueName))
            .Concat(options.ReceiveRoutes.Where(route => route.SubscriptionName is null).Select(route => route.QueueOrTopicName))
            .Distinct()
            .ToList();

        ReceiverQueues = options.ReceiveRoutes.Where(route => route.SubscriptionName is null)
            .GroupBy(route => route.QueueOrTopicName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().UseSessions, StringComparer.OrdinalIgnoreCase);

        AnswerQueueName = string.IsNullOrWhiteSpace(options.AnswerQueue) ? null : options.AnswerQueue;

        TopicNames = options.EventRoutes.Select(route => route.TopicName)
            .Concat(options.ReceiveRoutes.Where(route => route.SubscriptionName is not null).Select(route => route.QueueOrTopicName))
            .Distinct()
            .ToList();

        Subscriptions = options.ReceiveRoutes
            .Where(route => route.SubscriptionName is not null)
            .GroupBy(route => (route.QueueOrTopicName.ToUpperInvariant(), route.SubscriptionName!.ToUpperInvariant()))
            .Select(subscription => new Subscription(
                subscription.First().QueueOrTopicName,
                subscription.First().SubscriptionName!,
                subscription.Select(route => route.MessageType).Distinct().ToList(),
                subscription.First().EndpointName,
                subscription.First().UseSessions))
            .ToList();
    }

    public string ConnectionString { get; }
    public string? Namespace { get; }
    public Func<IServiceProvider, TokenCredential>? CredentialFactory { get; }
    public IReadOnlyList<string> QueueNames { get; }
    public IReadOnlyDictionary<string, bool> ReceiverQueues { get; }

    // Created with sessions; null without one.
    public string? AnswerQueueName { get; }
    public IReadOnlyList<string> TopicNames { get; }
    public IReadOnlyList<Subscription> Subscriptions { get; }

    internal class Subscription
    {
        public Subscription(string topicName, string subscriptionName, IReadOnlyList<Type> messageTypes,
            string? endpointName, bool useSessions)
        {
            TopicName = topicName;
            SubscriptionName = subscriptionName;
            MessageTypes = messageTypes;
            EndpointName = endpointName;
            UseSessions = useSessions;
        }

        public string TopicName { get; }
        public string SubscriptionName { get; }
        public IReadOnlyList<Type> MessageTypes { get; }
        public string? EndpointName { get; }
        public bool UseSessions { get; }
    }
}
