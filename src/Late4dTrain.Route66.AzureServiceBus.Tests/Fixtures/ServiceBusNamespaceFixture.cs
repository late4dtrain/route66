using System.Collections.Concurrent;
using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

public class ServiceBusNamespaceFixture
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(ServiceBusNamespaceTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _topicName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly Handled _handled = new();
    private ServiceProvider? _serviceProvider;
    private Exception? _settlementFailure;
    private string? _settlementOutcome;
    private string[] _commandIds = [];

    public void GivenAQueueWithAManualReceiver()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(routes => routes.UseAzureServiceBus(_connectionString, bus =>
        {
            bus.Send<MakeDinner>().To(_queueName);
            bus.Receive<MakeDinner>().From(_queueName);
        }));
        _serviceProvider = services.BuildServiceProvider();
    }

    public async Task WhenSendingAndReceivingABatchAsync()
    {
        var admin = new ServiceBusAdministrationClient(_connectionString);
        await using var provider = _serviceProvider!;
        await admin.CreateQueueAsync(_queueName);
        try
        {
            var items = Enumerable.Range(0, 3).Select(_ => new BatchItem<MakeDinner>(new MakeDinner(Guid.NewGuid()))).ToArray();
            _commandIds = items.Select(i => i.Metadata.MessageId).ToArray();
            using var timeout = new CancellationTokenSource(WaitLimit);
            var results = await provider.GetRequiredService<IBatchRouter>().SendBatchAsync(items, cancellationToken: timeout.Token);
            results.Select(r => r.MessageId).ShouldBe(_commandIds);
            results.ShouldAllBe(r => r.Status == BatchStatus.Confirmed);

            await using var client = new ServiceBusClient(_connectionString);
            await using var receiver = client.CreateReceiver(_queueName);
            var loop = provider.GetRequiredService<ServiceBusReceiveLoop>();
            foreach (var _ in items)
            {
                var received = (await receiver.ReceiveMessageAsync(WaitLimit, timeout.Token)).ShouldNotBeNull();
                await loop.HandleAsync(new ProcessMessageEventArgs(received, receiver, timeout.Token));
            }
        }
        finally
        {
            await admin.DeleteQueueAsync(_queueName);
        }
    }

    public void ThenEachCommandShouldBeHandledWithItsOriginalId() =>
        _handled.Commands.ShouldBe(_commandIds, ignoreOrder: true);

    public async Task WhenProcessingTheFirstDeliveryAfterItsLockExpires()
    {
        var admin = new ServiceBusAdministrationClient(_connectionString);
        await admin.CreateQueueAsync(new CreateQueueOptions(_queueName) { LockDuration = TimeSpan.FromSeconds(5) });
        try
        {
            await using var provider = _serviceProvider!;
            await using var client = new ServiceBusClient(_connectionString);
            await using var receiver = client.CreateReceiver(_queueName);
            using var metrics = new MetricCollector<long>(provider.GetRequiredService<Route66Metrics>().Meter, "route66.settlements");
            await provider.GetRequiredService<ICommandRouter>().SendAsync(new MakeDinner(Guid.NewGuid()));
            var message = (await receiver.ReceiveMessageAsync(WaitLimit)).ShouldNotBeNull();
            // Receiving the same message again proves the original lock expired, independent of clock skew.
            var next = (await receiver.ReceiveMessageAsync(WaitLimit)).ShouldNotBeNull();
            next.MessageId.ShouldBe(message.MessageId);
            next.LockToken.ShouldNotBe(message.LockToken);
            var loop = provider.GetRequiredService<ServiceBusReceiveLoop>();
            _settlementFailure = await Record.ExceptionAsync(() => loop.HandleAsync(
                new ProcessMessageEventArgs(message, receiver, CancellationToken.None)));
            _settlementOutcome = (string?)metrics.GetMeasurementSnapshot().ShouldHaveSingleItem().Tags["route66.settlement.outcome"];
        }
        finally
        {
            await admin.DeleteQueueAsync(_queueName);
        }
    }

    public void ThenCompletionShouldHaveFailedWithLockLoss()
    {
        _settlementFailure.ShouldBeOfType<ServiceBusException>().Reason.ShouldBe(ServiceBusFailureReason.MessageLockLost);
        _settlementOutcome.ShouldBe("failed");
        _handled.Commands.ShouldHaveSingleItem();
    }

    public void GivenAnApplicationThatCreatesItsQueueTopicAndSubscriptionAndReceivesOnlyDinnerIsReadyFromTheTopic()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddRoute66(route66Options =>
        {
            route66Options.MessageTypePrefix = "com.late4dtrain";
            route66Options.UseAzureServiceBus(_connectionString, serviceBus =>
            {
                serviceBus.Send<MakeDinner>().To(_queueName);
                serviceBus.Receive<MakeDinner>().From(_queueName);
                serviceBus.Publish<DinnerIsReady>().To(_topicName);
                serviceBus.Publish<DinnerCancelled>().To(_topicName);
                serviceBus.Receive<DinnerIsReady>().From(_topicName, "kitchen");
            }).EnsureCreated();
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenTheApplicationStarts()
    {
        foreach (var hostedService in _serviceProvider!.GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public void WhenItSendsMakeDinnerAndPublishesDinnerCancelledThenDinnerIsReady()
    {
        var router = _serviceProvider!.GetRequiredService<IRoute66Router>();
        var dinnerId = Guid.NewGuid();

        router.SendAsync(new MakeDinner(dinnerId)).GetAwaiter().GetResult();
        router.PublishAsync(new DinnerCancelled(dinnerId)).GetAwaiter().GetResult();
        router.PublishAsync(new DinnerIsReady(dinnerId)).GetAwaiter().GetResult();
    }

    public void ThenTheSubscriptionShouldSelectOnlyDinnerIsReady()
    {
        WithCleanUpOnFailure(() =>
        {
            var administrationClient = new ServiceBusAdministrationClient(_connectionString);
            var rules = new List<RuleProperties>();
            var pages = administrationClient.GetRulesAsync(_topicName, "kitchen").GetAsyncEnumerator();
            while (pages.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                rules.Add(pages.Current);
            }

            var rule = rules.ShouldHaveSingleItem();
            rule.Name.ShouldBe("com.late4dtrain.dinner_is_ready");
            rule.Filter.ShouldBeOfType<CorrelationRuleFilter>().ApplicationProperties.ShouldContainKeyAndValue("cloudEvents_type", "com.late4dtrain.dinner_is_ready");
        });
    }

    public void ThenTheCommandAndTheReceivedEventShouldBeHandled()
    {
        WithCleanUpOnFailure(() =>
        {
            WaitUntil(() => _handled.Commands.Count >= 1 && _handled.Events.Count >= 1);

            _handled.Commands.ShouldHaveSingleItem();
            _handled.Events.ShouldHaveSingleItem();
        });
    }

    public void ThenDinnerCancelledShouldNeverHaveReachedTheSubscription()
    {
        try
        {
            StopApplication();

            var client = new ServiceBusClient(_connectionString);
            try
            {
                var subscription = client.CreateReceiver(_topicName, "kitchen");
                var deadLetters = client.CreateReceiver(_topicName, "kitchen", new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter });

                subscription.PeekMessageAsync().GetAwaiter().GetResult().ShouldBeNull();
                deadLetters.PeekMessageAsync().GetAwaiter().GetResult().ShouldBeNull();
            }
            finally
            {
                client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            DeleteEntities();
        }
    }

    private void StopApplication()
    {
        var serviceProvider = _serviceProvider;
        if (serviceProvider is null)
        {
            return;
        }

        _serviceProvider = null;
        foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void WithCleanUpOnFailure(Action assert)
    {
        try
        {
            assert();
        }
        catch
        {
            StopApplication();
            DeleteEntities();
            throw;
        }
    }

    // Deleting the topic deletes its subscriptions too.
    private void DeleteEntities()
    {
        var administrationClient = new ServiceBusAdministrationClient(_connectionString);
        if (administrationClient.QueueExistsAsync(_queueName).GetAwaiter().GetResult())
        {
            administrationClient.DeleteQueueAsync(_queueName).GetAwaiter().GetResult();
        }

        if (administrationClient.TopicExistsAsync(_topicName).GetAwaiter().GetResult())
        {
            administrationClient.DeleteTopicAsync(_topicName).GetAwaiter().GetResult();
        }
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(100);
        }
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record DinnerCancelled(Guid DinnerId) : IEvent;

    public sealed class Handled
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
    }

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly Handled _handled;

        public MakeDinnerHandler(Handled handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _handled.Commands.Enqueue(context.MessageId);
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        private readonly Handled _handled;

        public DinnerIsReadyHandler(Handled handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handled.Events.Enqueue(context.MessageId);
            return Task.CompletedTask;
        }
    }
}
