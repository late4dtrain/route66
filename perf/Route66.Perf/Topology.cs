using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
#if !BASELINE
using Late4dTrain.Route66.Capacity;
#endif

namespace Route66.Perf;

[MessageType("perf.event")]
internal sealed record Notice(int Index, string Data) : IEvent;

[MessageType("perf.command")]
internal sealed record Request(int Index, string Data) : ICommand;

internal sealed class Subscriber(Workload plan, Ledger ledger, int replica, int subscriber)
    : IEventHandler<Notice>, ICommandHandler<Request>
{
    public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token) =>
        HandleAsync(context, context.Message.Index, token);
    public Task HandleAsync(IMessageContext<Request> context, CancellationToken token) =>
        HandleAsync(context, context.Message.Index, token);

    private async Task HandleAsync(IMessageContext context, int index, CancellationToken token)
    {
        if (context.MessageId != plan.Id(index)) throw new InvalidDataException();
        if (!plan.Direct)
        {
            var metadata = ((IMessageMetadataContext)context).Metadata;
            if (metadata.Source != plan.Producer || metadata.Event.StreamKey != plan.StreamKey(index) ||
                metadata.Event.Sequence != plan.Sequence(index)) throw new InvalidDataException();
        }
        if (plan.SlowMs > 0 && (plan.Fault != "slow" || InSlowWindow(index)))
            await Task.Delay(plan.SlowMs, token);
        if (!plan.TwoEffects) ledger.RecordEffect(index, subscriber, replica, completesHandler: true);
        else
        {
            await context.SendAsync(new Effect(index, subscriber, 0), token);
            await context.SendAsync(new Effect(index, subscriber, 1), token);
            ledger.RecordHandler(index, subscriber);
        }
    }

    private bool InSlowWindow(int index)
    {
        double seconds = plan.Due(index) / (double)System.Diagnostics.Stopwatch.Frequency - 2 * plan.StageSeconds;
        return seconds >= 0 && seconds < plan.FaultSeconds;
    }
}

internal static class Topology
{
    public static ServiceProvider Build(Workload plan, Ledger ledger, int replica = -1)
    {
        var services = new ServiceCollection();
        var endpoints = Enumerable.Range(0, plan.Subscribers);
        Subscriber Handler(int subscriber) => new(plan, ledger, Math.Max(replica, 0), subscriber);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(replica < 0 ? plan.Producer : plan.Owner);
            if (plan.TwoEffects && (plan.Direct || replica >= 0))
            {
                services.AddSingleton<ICommandHandler<Effect>>(new ApplyEffect(ledger, Math.Max(replica, 0)));
                if (plan.Receipt == "saga") services.AddSingleton(Handler(0));
                Persistence.Configure(routes, plan);
            }
            if (plan.Direct)
            {
                if (plan.Command) services.AddSingleton<ICommandHandler<Request>>(Handler(0));
                else if (plan.Receipt != "saga")
                    foreach (int i in endpoints) services.AddSingleton<IEventHandler<Notice>>(Handler(i));
                routes.UseDirect(d =>
                {
                    if (plan.Command) d.Send<Request>();
                    else d.Publish<Notice>();
                });
                return;
            }

            string connection = Workload.Connection(plan.Transport);
#if !BASELINE
            var capacity = plan.Inflight == 0 ? null : new BrokerCapacityOptions
            {
                MaxInFlight = plan.Inflight,
                QueueLimit = plan.QueueLimit,
                RatePerSecond = plan.RateLimit,
                Burst = plan.Burst,
                AdmissionTimeout = TimeSpan.FromMilliseconds(plan.AdmissionMs)
            };
#endif
            if (plan.Transport == "rabbitmq")
            {
                var rabbit = routes.UseRabbitMq(connection, mq =>
                {
                    mq.MaxConcurrentMessages = (ushort)plan.Workers;
#if !BASELINE
                    mq.Capacity = capacity;
                    if (plan.Prefetch != 0) mq.PrefetchCount = (ushort)plan.Prefetch;
                    mq.PublisherPool.Size = plan.Pool;
#endif
                    if (replica < 0)
                    {
                        if (plan.Command) mq.Send<Request>().To(plan.Queue(0));
                        else mq.Publish<Notice>().RequireRoute().To(plan.RunId, "event");
                    }
                    else if (plan.Command) mq.Receive<Request>().WithHandler(_ => Handler(0)).From(plan.Queue(0));
                    else foreach (int i in endpoints)
                    {
                        var receive = mq.Receive<Notice>().Endpoint(plan.Queue(i));
                        if (plan.Receipt != "saga") receive.WithHandler(_ => Handler(i));
                        receive.RequireHandler().From(plan.Queue(i)).BoundTo(plan.RunId, "event");
                    }
                });
                if (replica == 0) rabbit.EnsureCreated();
            }
            else
            {
                var serviceBus = routes.UseAzureServiceBus(connection, bus =>
                {
                    bus.MaxConcurrentMessages = plan.Workers;
#if !BASELINE
                    bus.Capacity = capacity;
                    bus.PrefetchCount = plan.Prefetch;
#endif
                    if (replica < 0)
                    {
                        if (plan.Command) bus.Send<Request>().To(plan.Queue(0));
                        else
                        {
                            var publish = bus.Publish<Notice>();
                            if (plan.Ordered) publish.UseSessions();
                            publish.To(plan.RunId);
                        }
                    }
                    else if (plan.Command) bus.Receive<Request>().WithHandler(_ => Handler(0)).From(plan.Queue(0));
                    else foreach (int i in endpoints)
                    {
                        var receive = bus.Receive<Notice>();
                        if (plan.Ordered) receive.UseSessions();
                        receive.Endpoint(plan.Queue(i));
                        if (plan.Receipt != "saga") receive.WithHandler(_ => Handler(i));
                        receive.RequireHandler().From(plan.RunId, plan.Queue(i));
                    }
                });
                if (replica == 0) serviceBus.EnsureCreated();
            }
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public static async Task CleanupAsync(Workload plan, CancellationToken token)
    {
        if (plan.Direct) return;
        string connection = Workload.Connection(plan.Transport);
        if (plan.Transport == "servicebus")
        {
            var admin = new ServiceBusAdministrationClient(connection);
            if (plan.Command) await admin.DeleteQueueAsync(plan.Queue(0), token);
            else await admin.DeleteTopicAsync(plan.RunId, token);
            return;
        }
        await using var client = await new ConnectionFactory { Uri = new Uri(connection) }.CreateConnectionAsync(token);
        await using var channel = await client.CreateChannelAsync(cancellationToken: token);
        for (int i = 0; i < plan.Subscribers; i++)
        {
            await channel.QueueDeleteAsync(plan.Queue(i), cancellationToken: token);
            await channel.QueueDeleteAsync(RabbitMqEntityCreator.GetDeadLetterQueueName(plan.Queue(i)), cancellationToken: token);
        }
        if (!plan.Command) await channel.ExchangeDeleteAsync(plan.RunId, cancellationToken: token);
    }
}
