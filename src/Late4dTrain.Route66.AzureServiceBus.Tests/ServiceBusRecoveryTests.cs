using AutoFixture.Xunit2;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusRecoveryTests
{
    [Theory]
    [InlineAutoData("transient")]
    [InlineAutoData("permanent")]
    [InlineAutoData("oversize")]
    public async Task SettlementDependsOnTheConfirmedHandoff(string fault, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAnOptedInReceiver(fault))
                .When(_ => scenario.WhenTheBrokerDeliversTheEvent())
                .Then(_ => scenario.ThenSettlementReflectsTheStoredResult())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData("query")]
    [InlineData("mixed")]
    [InlineData("unbound")]
    [InlineData("subscription")]
    [InlineData("subscription-path")]
    [InlineData("subscription-dlq")]
    [InlineData("loop")]
    public void InvalidEndpointMappingsFailAtRegistration(string error)
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, transport =>
            {
                switch (error)
                {
                    case "loop":
                        transport.Receive<Placed>().DurableRetry("orders", true).From("orders/$DeadLetterQueue");
                        break;
                    case "query":
                        transport.Receive<Lookup>().DurableRetry("orders").From("orders");
                        break;
                    case "mixed":
                        transport.Receive<Placed>().DurableRetry("orders").From("orders");
                        transport.Receive<Other>().From("orders");
                        break;
                    case "unbound":
                        transport.Receive<Placed>().DurableRetry("orders");
                        break;
                    case "subscription":
                        transport.Receive<Placed>().DurableRetry("orders", true).From("orders", "reader");
                        transport.Receive<Other>().DurableRetry("orders").From("ORDERS", "READER");
                        break;
                    case "subscription-path":
                        transport.Receive<Placed>().DurableRetry("orders", true).From("orders", "reader");
                        transport.Receive<Other>().From("ORDERS/Subscriptions/reader");
                        break;
                    case "subscription-dlq":
                        transport.Receive<Other>().From("orders/Subscriptions/reader/$DeadLetterQueue");
                        transport.Receive<Placed>().DurableRetry("orders", true).From("orders", "reader");
                        break;
                }
            });
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigurationRequiresARecoveryServiceBeforeStartingTheReceiver(bool register)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionString"] = ServiceBusReceiveFixture.ReceiverSettings,
            ["Receive:0:MessageType"] = "order.placed",
            ["Receive:0:Queue"] = "orders",
            ["Receive:0:RecoveryEndpoint"] = "projection",
            ["Receive:0:ImportDeadLetters"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IEventHandler<Placed>>(new Scenario());
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            if (register)
            {
                routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            }
            routes.UseAzureServiceBus(configuration);
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        if (!register)
        {
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ServiceBusReceiveLoop>())
                .Message.ShouldContain(nameof(IBrokerRecovery));
            return;
        }
        provider.GetRequiredService<ServiceBusReceiveLoop>().ValidateHandlers();
        var endpoint = provider.GetServices<BrokerEndpoint>().ShouldHaveSingleItem();
        endpoint.Id.ShouldBe("projection");
        endpoint.Binding.Length.ShouldBe(64);
        var importer = provider.GetServices<ServiceBusDeadLetterImporter>().ShouldHaveSingleItem();
        importer.EndpointId.ShouldBe(endpoint.Id);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => importer.ImportAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => importer.ImportAsync(101));
    }

    [Theory]
    [InlineData(AmqpMessageBodyType.Value)]
    [InlineData(AmqpMessageBodyType.Sequence)]
    public async Task AnUnreadableDeadLetterIsParkedWithoutAnExecutableContract(AmqpMessageBodyType type)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
                bus.Receive<Placed>().DurableRetry("orders", importDeadLetters: true).From("orders"));
        });
        await using var provider = services.BuildServiceProvider();
        var importer = provider.GetRequiredService<ServiceBusDeadLetterImporter>();
        var receiver = new RecordingServiceBusReceiver();
        var malformed = UnsupportedAmqpMessage.Create(type);
        await importer.ImportOneAsync(receiver, malformed, default);
        await importer.ImportOneAsync(receiver, malformed, default);
        receiver.Settlements.ShouldBe(new[] { "completed", "completed" });
        var item = (await provider.GetRequiredService<RecoveryDispatcher>().ListAsync()).ShouldHaveSingleItem();
        item.CanResume.ShouldBeFalse();
        item.Status.ShouldBe(RecoveryStatus.Quarantined);
        item.BlockedReason.ShouldBe("unreadable");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadLetterImportSettlesOnceWhenCancelledOrWhenACompletionIsUncertain(bool cancel)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, bus =>
                bus.Receive<Placed>().DurableRetry("orders", importDeadLetters: true).From("orders"));
        });
        await using var provider = services.BuildServiceProvider();
        var importer = provider.GetRequiredService<ServiceBusDeadLetterImporter>();
        var receiver = new UncertainCompletion();
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(body: BinaryData.FromString("unreadable"));
        var action = () => importer.ImportOneAsync(receiver, message, new CancellationToken(cancel));
        if (cancel)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(action);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(action);
        }
        receiver.Settlements.ShouldHaveSingleItem().ShouldBe(cancel ? "abandon" : "complete");
        (await provider.GetRequiredService<RecoveryDispatcher>().ListAsync()).Count.ShouldBe(cancel ? 0 : 1);
    }

    private sealed class UncertainCompletion : ServiceBusReceiver
    {
        public List<string> Settlements { get; } = new();

        public override Task CompleteMessageAsync(ServiceBusReceivedMessage message, CancellationToken cancellationToken = default)
        {
            Settlements.Add("complete");
            throw new IOException("Completion result unknown.");
        }

        public override Task AbandonMessageAsync(ServiceBusReceivedMessage message, IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        {
            Settlements.Add("abandon");
            return Task.CompletedTask;
        }
    }

    [MessageType("order.placed")]
    public sealed record Placed(int Order) : IEvent;
    public sealed record Other : IEvent;
    public sealed record Lookup : IQuery<string>;

    public sealed class Scenario : IEventHandler<Placed>, IAsyncDisposable
    {
        private ServiceProvider _services = null!;
        private int _attempts;
        private string _fault = null!;
        private readonly RecordingServiceBusReceiver _settlements = new();

        public void GivenAnOptedInReceiver(string fault)
        {
            _fault = fault;
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseAzureServiceBus(ServiceBusReceiveFixture.ReceiverSettings, transport =>
                    transport.Receive<Placed>().RequireHandler().DurableRetry("projection").From("orders"));
                routes.UseRecoverability<Placed>(options =>
                {
                    options.MaxRetries = 2;
                    options.InitialDelay = TimeSpan.Zero;
                });
                routes.UseRecovery(options =>
                {
                    options.UseInMemoryStoreForTests();
                    if (fault == "oversize")
                    {
                        options.Policy.MaxBodyBytes = 1;
                    }
                });
            });
            _services = services.BuildServiceProvider(validateScopes: true);
        }

        public async Task WhenTheBrokerDeliversTheEvent()
        {
            var envelope = await new MessageEnvelopeFactory(new Uri("urn:sender"))
                .CreateAsync(new Placed(42), new SystemTextJsonMessageSerializer());
            var receiver = _services.GetRequiredService<ServiceBusReceiveLoop>();
            var message = ServiceBusReceiveFixture.AsReceived(ServiceBusMessageFactory.Create(envelope));
            var delivery = new ProcessMessageEventArgs(message, _settlements, CancellationToken.None);
            await receiver.HandleAsync(delivery);
            if (_fault == "transient")
            {
                await receiver.HandleAsync(delivery);
            }
        }

        public async Task ThenSettlementReflectsTheStoredResult()
        {
            _attempts.ShouldBe(_fault == "permanent" ? 1 : 3);
            var rows = await _services.GetRequiredService<RecoveryDispatcher>().ListAsync();
            if (_fault == "transient")
            {
                rows.ShouldHaveSingleItem().Status.ShouldBe(RecoveryStatus.Pending);
            }
            else
            {
                rows.ShouldBeEmpty();
            }
            _settlements.Settlements.ShouldBe(_fault switch
            {
                "transient" => new[] { "completed", "completed" },
                "oversize" => new[] { "abandoned" },
                _ => new[] { "dead-lettered" }
            });
        }

        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken cancellationToken)
        {
            _attempts++;
            if (_fault == "permanent")
            {
                throw new DeadLetterMessageException("Permanent rejection.");
            }
            throw new IOException("Projection unavailable.");
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }
}
