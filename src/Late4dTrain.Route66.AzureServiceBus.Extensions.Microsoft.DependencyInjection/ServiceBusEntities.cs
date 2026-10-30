using System;
using System.Collections.Generic;
using System.Linq;

namespace Late4dTrain.Route66.DependencyInjection;

// What one UseAzureServiceBus(…).EnsureCreated() creates: every queue and topic its routes send, publish or query to or
// receive from, every subscription it receives from, with the message types received there, and its answer queue.
internal class ServiceBusEntities
{
    public ServiceBusEntities(Route66AzureServiceBusOptions options)
    {
        ConnectionString = options.ConnectionString;

        QueueNames = options.CommandRoutes.Select(route => route.QueueName)
            .Concat(options.QueryRoutes.Select(route => route.QueueName))
            .Concat(options.ReceiveRoutes.Where(route => route.SubscriptionName is null).Select(route => route.QueueOrTopicName))
            .Distinct()
            .ToList();

        AnswerQueueName = string.IsNullOrWhiteSpace(options.AnswerQueue) ? null : options.AnswerQueue;

        TopicNames = options.EventRoutes.Select(route => route.TopicName)
            .Concat(options.ReceiveRoutes.Where(route => route.SubscriptionName is not null).Select(route => route.QueueOrTopicName))
            .Distinct()
            .ToList();

        Subscriptions = options.ReceiveRoutes
            .Where(route => route.SubscriptionName is not null)
            .GroupBy(route => (route.QueueOrTopicName, SubscriptionName: route.SubscriptionName!))
            .Select(subscription => new Subscription(
                subscription.Key.QueueOrTopicName,
                subscription.Key.SubscriptionName,
                subscription.Select(route => route.MessageType).Distinct().ToList()))
            .ToList();
    }

    public string ConnectionString { get; }
    public IReadOnlyList<string> QueueNames { get; }

    // Created with sessions; null without one.
    public string? AnswerQueueName { get; }
    public IReadOnlyList<string> TopicNames { get; }
    public IReadOnlyList<Subscription> Subscriptions { get; }

    internal class Subscription
    {
        public Subscription(string topicName, string subscriptionName, IReadOnlyList<Type> messageTypes)
        {
            TopicName = topicName;
            SubscriptionName = subscriptionName;
            MessageTypes = messageTypes;
        }

        public string TopicName { get; }
        public string SubscriptionName { get; }
        public IReadOnlyList<Type> MessageTypes { get; }
    }
}
