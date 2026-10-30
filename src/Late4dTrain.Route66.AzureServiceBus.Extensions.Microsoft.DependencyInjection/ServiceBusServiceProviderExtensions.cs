using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.AzureServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class ServiceBusServiceProviderExtensions
{
    // Creates what every UseAzureServiceBus(…).EnsureCreated() uses, if it doesn't exist: what EnsureCreated() does at
    // startup, for applications without the Generic Host, and for tests. Topics are created before their subscriptions.
    public static async Task EnsureServiceBusEntitiesCreatedAsync(this IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusEntityCreator>() ?? (ILogger)NullLogger.Instance;

        foreach (var entities in serviceProvider.GetServices<ServiceBusEntities>())
        {
            var administrationClient = serviceProvider.GetRequiredService<ServiceBusAdministrationClientFactory>().Create(entities.ConnectionString);
            var creator = new ServiceBusEntityCreator(administrationClient, logger);

            foreach (var queueName in entities.QueueNames)
            {
                await creator.EnsureQueueCreatedAsync(queueName, cancellationToken);
            }

            if (entities.AnswerQueueName is not null)
            {
                await creator.EnsureAnswerQueueCreatedAsync(entities.AnswerQueueName, cancellationToken);
            }

            foreach (var topicName in entities.TopicNames)
            {
                await creator.EnsureTopicCreatedAsync(topicName, cancellationToken);
            }

            foreach (var subscription in entities.Subscriptions)
            {
                var messageTypeNames = serviceProvider.GetMessageTypesByName(subscription.MessageTypes).Keys.ToList();
                await creator.EnsureSubscriptionCreatedAsync(subscription.TopicName, subscription.SubscriptionName, messageTypeNames, cancellationToken);
            }
        }
    }
}
