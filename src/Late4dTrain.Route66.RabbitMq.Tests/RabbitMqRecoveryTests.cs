using System.Reflection;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqRecoveryTests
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
    [InlineData("loop")]
    [InlineData("shared")]
    public void InvalidEndpointMappingsFailAtRegistration(string error)
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, transport =>
            {
                switch (error)
                {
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
                    case "loop":
                        transport.Receive<Placed>().DurableRetry("orders", "orders").From("orders");
                        break;
                    case "shared":
                        transport.Receive<Placed>().DurableRetry("orders", "dead").From("orders");
                        transport.Receive<Placed>().DurableRetry("orders2", "dead").From("orders2");
                        break;
                }
            });
        }));
    }

    [Theory]
    [InlineData("orders", "custom.dead")]
    [InlineData("other", "other.dead-letter")]
    public async Task ProvisioningUsesTheRegisteredImportQueueEvenForAnEarlierSender(string destination, string expected)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                mq.Query<Lookup>().To(destination)).EnsureCreated();
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                mq.Receive<Placed>().DurableRetry("orders", "custom.dead").From("orders")).EnsureCreated();
        });
        await using var provider = services.BuildServiceProvider();
        var declarations = provider.GetServices<RabbitMqEntities>().ToArray();
        declarations[0].DeadLetterQueueNames[destination].ShouldBe(expected);
        declarations[1].DeadLetterQueueNames["orders"].ShouldBe("custom.dead");
    }

    [Theory]
    [AutoData]
    public async Task LaterRouteRegistrationsDoNotRetargetAnExistingProvider(string queue)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
            {
                mq.Receive<Other>().From("other");
                mq.Query<Lookup>().To(queue);
            }).EnsureCreated();
        });
        await using var first = services.BuildServiceProvider();
        services.AddRoute66(routes =>
        {
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                mq.Receive<Placed>().DurableRetry("orders", "custom.dead").From(queue));
        });
        await using var second = services.BuildServiceProvider();
        first.GetRequiredService<RabbitMqEntities>().DeadLetterQueueNames[queue].ShouldBe(queue + ".dead-letter");
        second.GetRequiredService<RabbitMqEntities>().DeadLetterQueueNames[queue].ShouldBe("custom.dead");
    }

    [Theory]
    [InlineData("custom.dead", "custom.dead")]
    [InlineData("other.dead-letter", "other")]
    public async Task ProvisioningRejectsAnImporterSharedWithAnotherQueue(string deadLetterQueue, string destination)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
            {
                mq.Query<Lookup>().To(destination);
                mq.Receive<Placed>().DurableRetry("orders", deadLetterQueue).From("orders");
            }).EnsureCreated();
        });
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RabbitMqEntities>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigurationRequiresARecoveryServiceBeforeStartingTheReceiver(bool register)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionString"] = RabbitMqReceiveFixture.ReceiverSettings,
            ["Receive:0:MessageType"] = "order.placed",
            ["Receive:0:Queue"] = "orders",
            ["Receive:0:RecoveryEndpoint"] = "projection",
            ["Receive:0:DeadLetterQueue"] = "orders.dead-letter"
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
            routes.UseRabbitMq(configuration);
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        if (!register)
        {
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RabbitMqReceiveLoop>())
                .Message.ShouldContain(nameof(IBrokerRecovery));
            return;
        }
        provider.GetRequiredService<RabbitMqReceiveLoop>().ValidateHandlers();
        var endpoint = provider.GetServices<BrokerEndpoint>().ShouldHaveSingleItem();
        endpoint.Id.ShouldBe("projection");
        endpoint.Binding.Length.ShouldBe(64);
        var importer = provider.GetServices<RabbitMqDeadLetterImporter>().ShouldHaveSingleItem();
        importer.EndpointId.ShouldBe(endpoint.Id);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => importer.ImportAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => importer.ImportAsync(101));
    }

    [Theory]
    [InlineData("unrouted")]
    [InlineData("foreign")]
    [InlineData("cancelled")]
    [InlineData("uncertain")]
    [InlineData("unreadable")]
    public async Task DeadLetterImportRequiresTheConfiguredOriginAndSettlesOnlyOnce(string fault)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
            routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, mq =>
                mq.Receive<Placed>().DurableRetry("orders", "dead").From("orders"));
        });
        await using var provider = services.BuildServiceProvider();
        var importer = provider.GetRequiredService<RabbitMqDeadLetterImporter>();
        var channel = DispatchProxy.Create<IChannel, ImportChannel>();
        var recorder = (ImportChannel)channel;
        recorder.FailAcknowledgement = fault == "uncertain";
        var properties = new BasicProperties();
        if (fault != "unrouted")
        {
            properties.Headers = new Dictionary<string, object?>
            {
                ["x-first-death-queue"] = "orders",
                ["x-last-death-queue"] = fault == "foreign" ? "other" : "orders"
            };
        }
        var delivery = new BasicGetResult(17, false, "", "dead", 0, properties, "unreadable"u8.ToArray());
        var action = () => importer.ImportOneAsync(channel, delivery, new CancellationToken(fault == "cancelled"));
        switch (fault)
        {
            case "unreadable": await action(); break;
            case "uncertain": await Assert.ThrowsAsync<IOException>(action); break;
            case "cancelled": await Assert.ThrowsAsync<OperationCanceledException>(action); break;
            default: await Assert.ThrowsAsync<InvalidOperationException>(action); break;
        }
        var stored = fault is "unreadable" or "uncertain";
        recorder.Settlements.ShouldHaveSingleItem().ShouldBe(stored ? "ack" : "requeue");
        var records = await provider.GetRequiredService<RecoveryDispatcher>().ListAsync();
        records.Count.ShouldBe(stored ? 1 : 0);
        if (stored)
        {
            records.Single().CanResume.ShouldBeFalse();
        }
    }

    public class ImportChannel : DispatchProxy
    {
        public List<string> Settlements { get; } = new();
        public bool FailAcknowledgement { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IChannel.BasicAckAsync))
            {
                Settlements.Add("ack");
                if (FailAcknowledgement)
                {
                    throw new IOException("Acknowledgement result unknown.");
                }
            }
            else if (targetMethod?.Name == nameof(IChannel.BasicNackAsync) && args![2] is true)
            {
                Settlements.Add("requeue");
            }
            else
            {
                throw new InvalidOperationException("Unexpected settlement.");
            }
            return ValueTask.CompletedTask;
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
        private RabbitMqReceiveFixture.SettlementChannel _settlements = null!;

        public void GivenAnOptedInReceiver(string fault)
        {
            _fault = fault;
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Placed>>(this);
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, transport =>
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
            var receiver = _services.GetRequiredService<RabbitMqReceiveLoop>();
            var channel = DispatchProxy.Create<IChannel, RabbitMqReceiveFixture.SettlementChannel>();
            _settlements = (RabbitMqReceiveFixture.SettlementChannel)channel;
            var delivery = new BasicDeliverEventArgs("consumer", 23, false, string.Empty, "orders",
                RabbitMqMessageFactory.CreateProperties(envelope), envelope.Data, CancellationToken.None);
            await receiver.HandleAsync(channel, delivery);
            if (_fault == "transient")
            {
                await receiver.HandleAsync(channel, delivery);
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
            if (_fault == "transient")
            {
                _settlements.Acknowledgements.Count.ShouldBe(2);
                _settlements.Rejections.ShouldBeEmpty();
            }
            else
            {
                _settlements.Acknowledgements.ShouldBeEmpty();
                _settlements.Rejections.ShouldHaveSingleItem().ShouldBe((23UL, _fault == "oversize"));
            }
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
