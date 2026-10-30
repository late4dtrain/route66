using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Late4dTrain.Route66.DependencyInjection;

public static class RabbitMqServiceProviderExtensions
{
    // Declares what every UseRabbitMq(…).EnsureCreated() uses, if it doesn't exist: what EnsureCreated() does at startup,
    // for applications without the Generic Host, and for tests. Exchanges and queues are declared before their bindings.
    public static async Task EnsureRabbitMqEntitiesCreatedAsync(this IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
    {
        var logger = serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<RabbitMqEntityCreator>() ?? (ILogger)NullLogger.Instance;

        foreach (var entities in serviceProvider.GetServices<RabbitMqEntities>())
        {
            var connection = serviceProvider.GetRequiredService<RabbitMqConnectionCache>().GetConnection(entities.ConnectionString);
            var creator = new RabbitMqEntityCreator(connection, logger);

            foreach (var exchangeName in entities.ExchangeNames)
            {
                await creator.EnsureExchangeCreatedAsync(exchangeName, cancellationToken);
            }

            foreach (var queueName in entities.QueueNames)
            {
                var created = await creator.EnsureQueueCreatedAsync(queueName, cancellationToken);
                if (created && entities.UnboundEventQueueNames.Contains(queueName))
                {
                    logger.LogWarning(
                        "Queue {QueueName} receives events but isn't bound to any exchange, so no events will reach it. Say where they're published with BoundTo(exchangeName, bindingKey) after its Receive<…>().From(…).",
                        queueName);
                }
            }

            foreach (var binding in entities.Bindings)
            {
                await creator.EnsureBindingCreatedAsync(binding.QueueName, binding.ExchangeName, binding.BindingKey, cancellationToken);
            }
        }
    }
}
