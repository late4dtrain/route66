using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests.Fixtures;

// Reopen each store between the retiring writer, a reader without the mapping
// and the repaired reader. Only the registered operation can consume a saved name.
internal sealed class SavedContractFixture(Func<IOutboxStore> open, Guid? id = null) : IEventTransport, ICommandTransport
{
    internal const string Previous = "shop.order.v1";
    private static readonly DateTimeOffset Occurrence = DateTimeOffset.UnixEpoch.AddHours(5);
    private static readonly DateTimeOffset ScheduledOccurrence = Occurrence.AddHours(1);
    private readonly Dictionary<string, (IMessage Message, MessageMetadata Metadata, MessageEnvelope Envelope)> _sent = new();
    private readonly string _source = $"urn:shop:{id ?? Guid.NewGuid():N}";
    private ProducerResult _result = null!;
    private int _conversions;

    [MessageType(Previous)]
    private sealed record OldOrder(int Number) : IEvent;
    [MessageType("shop.order.v2")]
    internal sealed record NewOrder(int OrderId) : IEvent;
    [MessageType("shop.issue-receipt.v2")]
    private sealed record IssueReceipt(int Number) : ICommand;

    public void Run()
    {
        this.Given(_ => GivenAPhaseThreeBatchAndAFailedProducerWithASchedule())
            .When(_ => WhenOnlyACommandMappingIsRegistered())
            .Then(_ => ThenTheEventMappingReleasesAllThreeKindsOfBatch())
            .And(_ => AndEveryIdentityAndOccurrenceIsPreserved())
            .BDDfy();
    }

    private ServiceProvider Build(bool previous = false, bool mapEvent = false)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri(_source);
            routes.AddEventRoute(previous ? typeof(OldOrder) : typeof(NewOrder), _ => this);
            routes.AddCommandRoute(typeof(IssueReceipt), _ => this);
            routes.UseOutbox(options =>
            {
                options.UseStore(_ => open()).EnsureCreated();
                options.ProducerOnly = true;
                options.MaxDeliveryAttempts = 1;
                if (!previous)
                {
                    options.MapSavedCommand<IssueReceipt>(Previous);
                    if (mapEvent)
                    {
                        options.MapSavedEvent<NewOrder>(Previous, body =>
                        {
                            _conversions++;
                            return new NewOrder(body.GetProperty("Number").GetInt32());
                        });
                    }
                }
            });
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task GivenAPhaseThreeBatchAndAFailedProducerWithASchedule()
    {
        await using var provider = Build(previous: true);
        _result = await provider.GetRequiredService<IProducerOutbox>().ExecuteAsync("submit", "v1", async (writer, token) =>
        {
            using (MessageScope.BeginSendingAs(MessageMetadata.FromSnapshot("producer", "conversation", "request",
                new EventMetadata(Occurrence, "orders/43", "urn:order:1", new Dictionary<string, string> { ["tenant"] = "shop" }, "order", 43))))
            {
                await writer.PublishAsync(new OldOrder(43), token);
            }
            using (MessageScope.BeginSendingAs(MessageMetadata.FromSnapshot("scheduled", "conversation", "request",
                new EventMetadata(Occurrence, "orders/44"))))
            {
                await writer.SchedulePublishAsync(new OldOrder(44), DateTimeOffset.UnixEpoch, token, ScheduledOccurrence);
            }
        });
        _result.Status.ShouldBe(ProducerStatus.Committed);
        (await provider.GetRequiredService<OutboxRecovery>().ListAsync()).ShouldHaveSingleItem().Reason.ShouldBe("send");

        var dispatcher = provider.GetRequiredService<OutboxDispatcher>();
        using var input = new StreamReader(typeof(SavedContractFixture).Assembly.GetManifestResourceStream("Phase3Batch.json")!);
        await using var receipt = (await dispatcher.Store.BeginAsync(dispatcher.Owner, "original", default)).ShouldNotBeNull();
        await receipt.CommitAsync(await input.ReadToEndAsync(), null, [], default);
    }

    public async Task WhenOnlyACommandMappingIsRegistered()
    {
        await using var provider = Build();
        var recovery = provider.GetRequiredService<OutboxRecovery>();
        await ResumeAllAsync(recovery);
        (await provider.GetRequiredService<OutboxDispatcher>().DrainAsync()).ShouldBe(3);
        var failures = await recovery.ListAsync();
        failures.Count.ShouldBe(3);
        failures.ShouldAllBe(item => item.Reason == "route" && item.NextIndex == 0);
        _sent.ShouldBeEmpty();
    }

    public async Task ThenTheEventMappingReleasesAllThreeKindsOfBatch()
    {
        await using var provider = Build(mapEvent: true);
        var recovery = provider.GetRequiredService<OutboxRecovery>();
        await ResumeAllAsync(recovery);
        var worker = provider.GetRequiredService<OutboxDispatcher>();
        (await worker.DrainAsync()).ShouldBe(3);
        (await worker.DrainAsync()).ShouldBe(0);
        (await recovery.ListAsync()).ShouldBeEmpty();
        var duplicate = await provider.GetRequiredService<IProducerOutbox>().ExecuteAsync("submit", "v1",
            (_, _) => throw new InvalidOperationException("A migration must not replace the producer operation."));
        duplicate.Status.ShouldBe(ProducerStatus.AlreadyCommitted);
        duplicate.MessageIds.ShouldBe(_result.MessageIds);
        duplicate.Schedules.ShouldBe(_result.Schedules);
    }

    private static async Task ResumeAllAsync(OutboxRecovery recovery)
    {
        foreach (var item in await recovery.ListAsync())
        {
            (await recovery.ResumeAsync(item.Id, item.Revision, Guid.NewGuid(), "Reader upgraded")).ShouldBeTrue();
        }
    }

    public void AndEveryIdentityAndOccurrenceIsPreserved()
    {
        _conversions.ShouldBe(3);
        _sent.Count.ShouldBe(4);
        _result.MessageIds.ShouldBe(new[] { "producer", "scheduled" });
        _sent["ordinary"].Message.ShouldBe(new NewOrder(41));
        _sent["ordinary"].Metadata.Event.OccurredAt.ShouldBeNull();
        _sent["command"].Message.ShouldBe(new IssueReceipt(42));
        _sent["producer"].Message.ShouldBe(new NewOrder(43));
        _sent["scheduled"].Message.ShouldBe(new NewOrder(44));
        _sent["scheduled"].Envelope.Time.ShouldBe(ScheduledOccurrence);
        _sent["scheduled"].Metadata.Event.Subject.ShouldBe("orders/44");
        var producer = _sent["producer"];
        producer.Envelope.Time.ShouldBe(Occurrence);
        producer.Envelope.Type.ShouldBe("shop.order.v2");
        producer.Metadata.Event.Subject.ShouldBe("orders/43");
        producer.Metadata.Event.Schema.ShouldBe("urn:order:1");
        producer.Metadata.Event.Extensions["tenant"].ShouldBe("shop");
        producer.Metadata.Event.StreamKey.ShouldBe("order");
        producer.Metadata.Event.Sequence.ShouldBe(43L);
        foreach (var (id, sent) in _sent)
        {
            sent.Envelope.Source.ShouldBe(_source);
            sent.Envelope.Id.ShouldBe(id);
            sent.Envelope.CorrelationId.ShouldBe("conversation");
            sent.Envelope.CausationId.ShouldBe("request");
        }
    }

    private async Task RecordAsync<T>(T message, CancellationToken token) where T : IMessage
    {
        if (message is OldOrder) throw new IOException("Transport unavailable.");
        var metadata = MessageMetadata.ForNewMessage();
        var envelope = await new MessageEnvelopeFactory(new Uri(_source)).CreateAsync(message, new SystemTextJsonMessageSerializer(), token);
        _sent.Add(metadata.MessageId, (message, metadata, envelope));
    }

    public Task PublishAsync<T>(T message, CancellationToken token = default) where T : IEvent => RecordAsync(message, token);
    public Task SendAsync<T>(T message, CancellationToken token = default) where T : ICommand => RecordAsync(message, token);
    public Task<ScheduledMessage> SchedulePublishAsync<T>(T message, DateTimeOffset at, CancellationToken token = default) where T : IEvent =>
        throw new NotSupportedException();
    public Task<bool> CancelScheduledPublishAsync<T>(string id, CancellationToken token = default) where T : IEvent =>
        throw new NotSupportedException();
    public Task<ScheduledMessage> ScheduleSendAsync<T>(T message, DateTimeOffset at, CancellationToken token = default) where T : ICommand =>
        throw new NotSupportedException();
    public Task<bool> CancelScheduledSendAsync<T>(string id, CancellationToken token = default) where T : ICommand =>
        throw new NotSupportedException();
}
