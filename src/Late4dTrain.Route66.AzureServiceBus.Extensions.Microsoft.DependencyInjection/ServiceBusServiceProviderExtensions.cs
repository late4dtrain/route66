using System;
using System.Collections.Generic;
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
        ServiceBusRoute66BuilderExtensions.ValidateSessionContracts(serviceProvider);
        var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<ServiceBusEntityCreator>() ?? (ILogger)NullLogger.Instance;

        foreach (var entities in serviceProvider.GetServices<ServiceBusEntities>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var factory = serviceProvider.GetRequiredService<ServiceBusAdministrationClientFactory>();
            var administrationClient = entities.CredentialFactory is null
                ? factory.Create(entities.ConnectionString)
                : factory.Create(entities.Namespace!, entities.CredentialFactory(serviceProvider) ??
                    throw new InvalidOperationException("The administration credential factory returned null."));
            var creator = new ServiceBusEntityCreator(administrationClient, logger);

            foreach (var queueName in entities.QueueNames)
            {
                if (entities.ReceiverQueues.TryGetValue(queueName, out var useSessions))
                    await creator.EnsureReceiverQueueCreatedAsync(queueName, useSessions, cancellationToken);
                else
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
                var endpoint = subscription.EndpointName is null ? null : serviceProvider.GetEventEndpoint(subscription.EndpointName);
                var names = serviceProvider.GetMessageTypesByName(subscription.MessageTypes);
                var selections = new List<(string Type, string? Subject)>();
                foreach (var pair in endpoint?.Bind(names) ?? names)
                {
                    var subjects = endpoint?.Subjects(pair.Value);
                    if (subjects is { Count: > 0 })
                    {
                        foreach (var subject in subjects) selections.Add((pair.Key, subject));
                    }
                    else
                    {
                        selections.Add((pair.Key, null));
                    }
                }

                await creator.EnsureSubscriptionCreatedAsync(subscription.TopicName, subscription.SubscriptionName,
                    selections, subscription.UseSessions, cancellationToken);
            }
        }
    }
}
