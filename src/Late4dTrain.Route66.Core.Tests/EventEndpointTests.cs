using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class EventEndpointTests
{
    [Theory]
    [AutoData]
    public async Task TwoGroupsRetryIndependentlyWithoutChangingProducerIdentity(Guid id)
    {
        await using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoSubscribers())
            .When(_ => scenario.WhenBothReceiveAnOldEvent())
            .Then(_ => scenario.ThenOnlyTheBoardRetriedAndBothCommitOnce())
            .BDDfy();
    }

    public sealed record Placed(int Amount) : IEvent;

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ACustomReceiverKeepsTheApplicationPolicyAndOnlyItsOwnDuplicateRecovery(bool all, Guid id)
    {
        var services = new ServiceCollection();
        var calls = 0;
        var probe = new RecoveryProbe();
        var other = new RecoveryProbe();
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ => calls++));
        services.AddKeyedSingleton<IDuplicateRecovery<Placed>>("board", probe);
        services.AddSingleton<IDuplicateRecovery<Placed>>(other);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:reader");
            routes.UseInbox(options =>
            {
                if (!all) options.For<Placed>();
                options.UseInMemoryStore();
            });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        // A custom transport can build its own endpoint without using the broker registration extensions.
        var receiver = new ReceivedMessageProcessor(provider.GetMessageTypesByName([typeof(Placed)]),
            new SystemTextJsonMessageSerializer(), provider.GetRequiredService<HandlerRunner>(),
            null, null, null, null, [typeof(Placed)], new EventEndpoint("board"));
        var input = Envelope("{}", id: id.ToString());
        (await receiver.ProcessAsync(input)).IsHandled.ShouldBeTrue();
        (await receiver.ReplayAsync(input)).IsHandled.ShouldBeTrue();
        calls.ShouldBe(1);
        probe.Calls.ShouldBe(1);
        other.Calls.ShouldBe(0);
    }

    private static MessageEnvelope Envelope(string json, string source = "urn:shop", string id = "42",
        string? name = null, string? subject = null, string? schema = null, string mediaType = "application/json") =>
        new(id, source, name ?? typeof(Placed).FullName!, DateTimeOffset.UnixEpoch, mediaType, "c", "p",
            System.Text.Encoding.UTF8.GetBytes(json))
        { Event = new EventMetadata(DateTimeOffset.UnixEpoch, subject, schema) };

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"amount\":1}")]
    [InlineData("{\"Amount\":-1}")]
    [InlineData("{\"Amount\":\"sensitive\"}")]
    [InlineData("invalid")]
    public async Task StrictContractsRejectInvalidDataBeforeTheCallback(string body)
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ => calls++));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:board");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.EventContract<Placed>("board", contract =>
            {
                contract.StrictIdentity = true;
                contract.Schema("v2");
                contract.MediaType("application/json");
                contract.ValidateData(data => JsonSerializer.Deserialize<JsonElement>(data.Span).TryGetProperty("Amount", out _));
                contract.Validate(x => x.Amount > 0);
            });
            routes.UseInbox(options => { options.For<Placed>("board"); options.UseInMemoryStore(); });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var receiver = Processor(provider, "board");
        (await receiver.ProcessAsync(Envelope(body, schema: "v2"))).RejectionReason.ShouldBe("Event conversion or validation failed.");
        const string valid = "{\"Amount\":1,\"Extra\":true}";
        foreach (var rejected in new[] { Envelope(valid, source: "", schema: "v2"), Envelope(valid, id: "", schema: "v2"),
            Envelope(valid, schema: "v3"), Envelope(valid, name: "v3", schema: "v2"), Envelope(valid, schema: "v2", mediaType: "text/xml") })
            (await receiver.ProcessAsync(rejected)).IsHandled.ShouldBeFalse();
        calls.ShouldBe(0);
        (await receiver.ProcessAsync(Envelope(valid, schema: "v2"))).IsHandled.ShouldBeTrue();
        (await receiver.ProcessAsync(Envelope("no longer readable", schema: "v2"))).IsHandled.ShouldBeTrue();
        (await receiver.ProcessAsync(Envelope(valid, source: "urn:other", schema: "v2"))).IsHandled.ShouldBeTrue();
        calls.ShouldBe(2);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("cycle")]
    [InlineData("missing")]
    [InlineData("alias")]
    [InlineData("primary")]
    [InlineData("overlap")]
    [InlineData("command")]
    public void AmbiguousEndpointConfigurationsAreRejectedAtRegistration(string mistake)
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:board");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            switch (mistake)
            {
                case "duplicate": routes.RegisterEndpoint("board", [typeof(Placed)]); break;
                case "command": routes.RegisterEndpoint("other", [typeof(Place)]); break;
                case "overlap":
                    routes.UseInbox(options => { options.For<Placed>("board"); options.UseInMemoryStore(); });
                    routes.UseOutbox(options => { options.ForEndpoint("board"); options.UseInMemoryStore(); });
                    break;
                default:
                    routes.EventContract<Placed>("board", contract =>
                    {
                        if (mistake == "primary")
                        {
                            contract.Alias(typeof(Placed).FullName!);
                            return;
                        }
                        contract.Convert("old", "next", data => data);
                        if (mistake == "cycle") contract.Convert("next", "old", data => data);
                        if (mistake == "alias") contract.Alias("old");
                    });
                    break;
            }
        }));
    }

    private sealed record Place : ICommand;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedReplayFailsBeforeReturningATask(bool named)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:reader");
            if (named) routes.RegisterEndpoint("board", [typeof(Placed)]);
        });
        await using var provider = services.BuildServiceProvider();
        var receiver = named ? Processor(provider, "board") : new ReceivedMessageProcessor(
            provider.GetMessageTypesByName([typeof(Placed)]), new SystemTextJsonMessageSerializer(),
            provider.GetRequiredService<HandlerRunner>());
        var unknown = Envelope("{}", name: "unknown");
        Assert.Throws<InvalidOperationException>(() => { _ = receiver.ReplayAsync(unknown); });
    }

    [Theory]
    [InlineData("filter", false)]
    [InlineData("convert", false)]
    [InlineData("data", false)]
    [InlineData("message", false)]
    [InlineData("filter", true)]
    [InlineData("convert", true)]
    [InlineData("data", true)]
    [InlineData("message", true)]
    public async Task ContractFailuresProtectCustomerDataAndRespectReceiverCancellation(string stage, bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        Exception Failure()
        {
            if (cancel) cancellation.Cancel();
            return stage == "filter" ? new FormatException("private metadata") : new OperationCanceledException("private data");
        }

        var services = new ServiceCollection();
        var calls = 0;
        var probe = new RecoveryProbe();
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ => calls++));
        services.AddKeyedSingleton<IDuplicateRecovery<Placed>>("board", probe);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:shop");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.UseInbox(options => { options.ForEndpoint("board"); options.UseInMemoryStore(); });
            routes.EventContract<Placed>("board", contract =>
            {
                contract.Filter(m => stage == "filter" && m.Event.Subject == "bad" ? throw Failure() : true);
                contract.Convert("old", data => stage == "convert" ? throw Failure() : data);
                contract.ValidateData(data => stage == "data" && data.Length > 2 ? throw Failure() : true);
                contract.Validate(m => stage == "message" && m.Amount < 0 ? throw Failure() : true);
            });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var receiver = Processor(provider, "board");
        var input = Envelope("{\"Amount\":-1}", name: "old", subject: "bad");
        if (cancel)
        {
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => receiver.ProcessAsync(input, cancellation.Token));
            error.CancellationToken.ShouldBe(cancellation.Token);
            calls.ShouldBe(0);
            return;
        }
        var rejected = await receiver.ProcessWithDeferralAsync(input);
        rejected.RejectionReason.ShouldBe(stage == "filter" ? "Event filtering failed." : "Event conversion or validation failed.");
        calls.ShouldBe(0);
        (await receiver.ProcessAsync(Envelope("{}"))).IsHandled.ShouldBeTrue();
        (await receiver.ReplayAsync(input)).IsHandled.ShouldBeTrue();
        calls.ShouldBe(1);
        probe.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("data")]
    [InlineData("message")]
    public async Task LaterChecksCannotDisableAnEarlierGuard(string check)
    {
        var calls = 0;
        var services = new ServiceCollection();
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ => calls++));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:shop");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.EventContract<Placed>("board", contract =>
            {
                contract.Filter(_ => check != "filter");
                contract.Filter(_ => true);
                contract.ValidateData(_ => check != "data");
                contract.ValidateData(_ => true);
                contract.Validate(_ => check != "message");
                contract.Validate(_ => true);
            });
        });
        await using var provider = services.BuildServiceProvider();
        var result = await Processor(provider, "board").ProcessAsync(Envelope("{}"));
        calls.ShouldBe(0);
        result.IsFiltered.ShouldBe(check == "filter");
        result.IsHandled.ShouldBe(check == "filter");
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 4)]
    public async Task RetryOverridesAreFrozenPerProvider(int level, int expected)
    {
        var services = new ServiceCollection();
        var calls = 0;
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ =>
        {
            calls++;
            throw new IOException();
        }));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:test");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.UseRecoverability(p => p.MaxRetries = 0);
            if (level >= 1) routes.UseRecoverability<Placed>(p => { p.MaxRetries = 1; p.InitialDelay = TimeSpan.Zero; });
            if (level >= 2) routes.UseRecoverability("board", p => { p.MaxRetries = 2; p.InitialDelay = TimeSpan.Zero; });
            if (level >= 3) routes.UseRecoverability<Placed>("board", p => { p.MaxRetries = 3; p.InitialDelay = TimeSpan.Zero; });
        });
        await using var original = services.BuildServiceProvider();
        services.AddRoute66(routes => routes.UseRecoverability<Placed>("board", p => p.Enabled = false));
        await using var replacement = services.BuildServiceProvider();
        (await Processor(original, "board").ProcessAsync(Envelope("{}"))).IsHandled.ShouldBeFalse();
        calls.ShouldBe(expected);
        await Assert.ThrowsAsync<IOException>(() => Processor(replacement, "board").ProcessAsync(Envelope("{}")));
        calls.ShouldBe(expected + 1);
    }

    [Theory]
    [InlineData(";charset=utf-8")]
    [InlineData("application/*")]
    [InlineData("text/")]
    public void AContractCannotAllowlistAnInvalidMediaTypeOrAnOversizedSubject(string mediaType)
    {
        var contract = new EventContract<Placed>();
        Assert.Throws<ArgumentException>(() => contract.MediaType(mediaType));
        Assert.Throws<ArgumentException>(() => contract.Subject(new string('x', 513)));
    }

    [Theory]
    [AutoData]
    public async Task AContractCannotBeChangedByHoldingTheRegistrationAfterStartup(Guid id)
    {
        var services = new ServiceCollection();
        EventContract<Placed>? settings = null;
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:test");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.EventContract<Placed>("board", options => settings = options);
        });
        settings!.Alias(id.ToString());
        services.AddRoute66(_ => { });
        await using var provider = services.BuildServiceProvider();
        (await Processor(provider, "board").ProcessAsync(Envelope("{}", name: id.ToString()))).IsHandled.ShouldBeFalse();
    }

    private sealed class RecoveryProbe : IDuplicateRecovery<Placed>
    {
        public int Calls { get; private set; }
        public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFilterDoesNotReserveFreshWorkOrHideCommittedRecovery(bool useOutbox)
    {
        var calls = 0;
        var probe = new RecoveryProbe();
        var other = new RecoveryProbe();
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IDuplicateRecovery<Placed>>("board", probe);
        services.AddSingleton<IDuplicateRecovery<Placed>>(other);
        services.AddKeyedTransient<IEventHandler<Placed>>("board", (_, _) => new Subscriber(_ => calls++));
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:reader");
            routes.RegisterEndpoint("board", [typeof(Placed)]);
            routes.EventContract<Placed>("board", c => { c.Subject("book"); c.Filter(x => x.Source == "urn:shop"); });
            if (useOutbox)
                routes.UseOutbox(o => { o.ForEndpoint("board"); o.UseInMemoryStore(); });
            else
                routes.UseInbox(o => { o.ForEndpoint("board"); o.UseInMemoryStore(); });
        });
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var receiver = Processor(provider, "board");
        var excluded = Envelope("unreadable", subject: "music");
        (await receiver.ProcessAsync(excluded)).IsFiltered.ShouldBeTrue();
        (await receiver.ProcessAsync(Envelope("invalid", "urn:other", subject: "book"))).IsFiltered.ShouldBeTrue();
        probe.Calls.ShouldBe(0);
        (await receiver.ProcessAsync(Envelope("{\"Amount\":1}", subject: "book"))).IsHandled.ShouldBeTrue();
        (await receiver.ProcessAsync(excluded)).IsFiltered.ShouldBeTrue();
        probe.Calls.ShouldBe(1);
        other.Calls.ShouldBe(0);
        calls.ShouldBe(1);
    }

    private sealed class Subscriber(Action<IMessageContext<Placed>> action) : IEventHandler<Placed>
    {
        public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token)
        {
            action(context);
            return Task.CompletedTask;
        }
    }

    private static ReceivedMessageProcessor Processor(IServiceProvider provider, string endpoint) =>
        new(provider.GetMessageTypesByName([typeof(Placed)]), new SystemTextJsonMessageSerializer(),
            provider.GetRequiredService<HandlerRunner>(), provider.GetService<IHandledMessageStore>(),
            null, null, null, [typeof(Placed)], provider.GetEventEndpoint(endpoint));

    private sealed class Cache : IHandledMessageStore
    {
        private readonly HashSet<string> _keys = new();
        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken) => Task.FromResult(_keys.Contains(messageId));
        public Task RememberAsync(string messageId, CancellationToken cancellationToken) => Task.FromResult(_keys.Add(messageId));
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private ServiceProvider _services = null!;
        private readonly List<MessageMetadata> _calls = new();
        private readonly List<Guid> _instances = new();
        private int _conversions;

        public void GivenTwoSubscribers()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IHandledMessageStore, Cache>();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:shop");
                foreach (var name in new[] { "board", "notify" })
                {
                    routes.RegisterEndpoint(name, [typeof(Placed)]);
                    routes.EventContract<Placed>(name, contract =>
                    {
                        contract.StrictIdentity = true;
                        contract.Convert("v1", "v2", data =>
                        {
                            _conversions++;
                            return data;
                        });
                        contract.Convert("v2", data =>
                            JsonSerializer.SerializeToUtf8Bytes(new Placed(JsonSerializer.Deserialize<int>(data.Span))));
                        contract.Validate(x => x.Amount > 0);
                    });
                    services.AddKeyedScoped<IEventHandler<Placed>>(name, (_, _) =>
                    {
                        var instance = Guid.NewGuid();
                        return new Subscriber(ctx =>
                        {
                            _instances.Add(instance);
                            _calls.Add(((IMessageMetadataContext)ctx).Metadata);
                            if (_calls.Count == 1) throw new IOException();
                        });
                    });
                }
                routes.UseRecoverability<Placed>("board", policy =>
                {
                    policy.MaxRetries = 1;
                    policy.InitialDelay = TimeSpan.Zero;
                });
            });
            _services = services.BuildServiceProvider(validateScopes: true);
        }

        public async Task WhenBothReceiveAnOldEvent()
        {
            var input = new MessageEnvelope(id.ToString(), "urn:producer", "v1", DateTimeOffset.UnixEpoch,
                "application/json", "correlation", "cause", "12"u8.ToArray());
            foreach (var name in new[] { "board", "notify", "board", "notify" })
            {
                var processor = Processor(_services, name);
                processor.ValidateHandlers(name);
                (await processor.ProcessAsync(input)).IsHandled.ShouldBeTrue();
            }
        }

        public void ThenOnlyTheBoardRetriedAndBothCommitOnce()
        {
            _calls.Select(x => x.Endpoint).ShouldBe(new[] { "board", "board", "notify" });
            _instances.Distinct().Count().ShouldBe(3);
            _conversions.ShouldBe(2);
            _calls.Select(x => x.Identity.StorageKey).Distinct().Count().ShouldBe(2);
            _calls.All(x => x.Source == "urn:producer" && x.WireType == "v1" && x.MessageId == id.ToString()
                && x.Event.OccurredAt == DateTimeOffset.UnixEpoch).ShouldBeTrue();
            _services.GetServices<IEventHandler<Placed>>().ShouldBeEmpty();
        }

        public ValueTask DisposeAsync() => _services?.DisposeAsync() ?? default;
    }
}
