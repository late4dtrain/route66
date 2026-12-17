using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusFluentReceiveTests;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public sealed class ServiceBusBatchTests
{
    [Theory]
    [AutoData]
    public void EventBatchesRespectSdkLimitsAndSessionBoundaries(Guid id)
    {
        using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenSessionEvents())
            .When(_ => fixture.WhenPublishingAsync())
            .Then(_ => fixture.ThenTheGroupsShouldPreserveSessionOrder())
            .And(_ => fixture.AndEachItemHasItsOwnEnvelopeAndTrace())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("oversized")]
    [InlineAutoData("session")]
    [InlineAutoData("bytes")]
    [InlineAutoData("cancel")]
    public void InvalidOrCancelledPreflightSendsNothing(string fault, Guid id)
    {
        using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenSessionEvents())
            .And(_ => fixture.GivenAFaultInTheLastGroup(fault))
            .When(_ => fixture.WhenPublishingAsync())
            .Then(_ => fixture.ThenNothingWasSent(fault))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("rejected", BatchStatus.Failed)]
    [InlineAutoData("timeout", BatchStatus.Unknown)]
    [InlineAutoData("cancel", BatchStatus.Unknown)]
    [InlineAutoData("between", BatchStatus.Unattempted)]
    public void InterruptedCommandsRetainIndexedProgress(string fault, BatchStatus expected, Guid id)
    {
        using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnInterruptionAfterTwoConfirmedCommands(fault))
            .When(_ => fixture.WhenSendingCommandsAsync())
            .Then(_ => fixture.ThenProgressStopsAtTheInterruptedGroup(expected))
            .BDDfy();
    }

    private sealed class Scenario : IDisposable
    {
        private readonly BatchSender _sender = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Route66Metrics _metrics = new();
        private readonly IBatchRouter _router;
        private readonly string _id;
        private readonly MetricCollector<long> _attempts;
        private BatchItem<OrderPlaced>[] _events = [];
        private BatchItem<PlaceOrder>[] _commands = [];
        private BatchLimits? _limits;
        private Exception? _error;
        private IReadOnlyList<BatchOutcome> _results = [];

        public Scenario(Guid id)
        {
            _id = id.ToString();
            var serializer = new SystemTextJsonMessageSerializer();
            var factory = new MessageEnvelopeFactory(new Uri("urn:orders"));
            _router = new Route66Router(
                new Dictionary<Type, ICommandTransport> { [typeof(PlaceOrder)] = new ServiceBusCommandTransport(_sender, factory, serializer, null, _metrics) },
                new Dictionary<Type, IEventTransport> { [typeof(OrderPlaced)] = new ServiceBusEventTransport(_sender, factory, serializer, null, _metrics, true) },
                new Dictionary<Type, IQueryTransport>());
            _attempts = new MetricCollector<long>(_metrics.Meter, "messaging.client.sent.messages");
        }

        public void GivenSessionEvents()
        {
            _events = new[] { "a", "a", "a", "b", "a" }.Select((key, i) =>
                new BatchItem<OrderPlaced>(new OrderPlaced(), new MessageMetadata(_id + i, _id, "cause" + i)
                {
                    Event = new EventMetadata(streamKey: key, sequence: i + 1)
                })).ToArray();
        }

        public void GivenAFaultInTheLastGroup(string fault)
        {
            if (fault == "oversized") _sender.Oversized = _events[^1].Metadata.MessageId;
            if (fault == "session") _events[^1] = new BatchItem<OrderPlaced>(new OrderPlaced());
            if (fault == "bytes") _limits = new BatchLimits(maxBytes: BatchSender.Size * 4 - 1);
            if (fault == "cancel") _sender.OnCreate = index => { if (index == 3) _stop.Cancel(); };
        }

        public async Task WhenPublishingAsync()
        {
            using var trace = RecordedSpans.BeginTrace();
            _error = await Record.ExceptionAsync(async () =>
            {
                _results = await _router.PublishBatchAsync(_events, _limits, _stop.Token);
            });
        }

        public void ThenTheGroupsShouldPreserveSessionOrder()
        {
            _error.ShouldBeNull();
            _sender.Attempted.Select(group => group.Count).ShouldBe(new[] { 2, 1, 1, 1 });
            _sender.Attempted.Select(group => group.Select(m => m.SessionId).Distinct().Single()).ShouldBe(new[] { "a", "a", "b", "a" });
            _results.Select(r => r.MessageId).ShouldBe(_events.Select(e => e.Metadata.MessageId));
            _results.ShouldAllBe(r => r.Status == BatchStatus.Confirmed);
            _attempts.GetMeasurementSnapshot().Select(m => m.Value).ShouldBe(new long[] { 2, 1, 1, 1 });
        }

        public void AndEachItemHasItsOwnEnvelopeAndTrace()
        {
            var messages = _sender.Attempted.SelectMany(group => group).ToArray();
            messages.Select(m => m.MessageId).ShouldBe(_results.Select(r => r.MessageId));
            messages.Select(m => m.ApplicationProperties["cloudEvents_traceparent"]).Distinct().Count().ShouldBe(messages.Length);
            for (var i = 0; i < messages.Length; i++)
            {
                messages[i].CorrelationId.ShouldBe(_id);
                messages[i].ApplicationProperties["cloudEvents_id"].ShouldBe(_id + i);
                messages[i].ApplicationProperties["cloudEvents_causationid"].ShouldBe("cause" + i);
            }
        }

        public void ThenNothingWasSent(string fault)
        {
            _error.ShouldNotBeNull().GetType().ShouldBe(fault switch
            {
                "oversized" => typeof(ArgumentException),
                "session" => typeof(InvalidOperationException),
                "bytes" => typeof(ArgumentOutOfRangeException),
                _ => typeof(OperationCanceledException)
            });
            _sender.Attempted.ShouldBeEmpty();
            _attempts.GetMeasurementSnapshot().ShouldBeEmpty();
        }

        public void GivenAnInterruptionAfterTwoConfirmedCommands(string fault)
        {
            _commands = Enumerable.Range(0, 5).Select(_ => new BatchItem<PlaceOrder>(new PlaceOrder())).ToArray();
            _sender.OnSend = index =>
            {
                if (fault == "between") _stop.Cancel();
                if (index != 1) return;
                if (fault == "cancel") _stop.Cancel();
                _stop.Token.ThrowIfCancellationRequested();
                throw new ServiceBusException("Send failed.", fault == "rejected"
                    ? ServiceBusFailureReason.MessageSizeExceeded : ServiceBusFailureReason.ServiceTimeout);
            };
        }

        public async Task WhenSendingCommandsAsync()
        {
            try
            {
                _results = await _router.SendBatchAsync(_commands, cancellationToken: _stop.Token);
            }
            catch (BatchCanceledException error)
            {
                _error = error;
                _results = error.Outcomes;
            }
        }

        public void ThenProgressStopsAtTheInterruptedGroup(BatchStatus expected)
        {
            if (_stop.IsCancellationRequested) _error.ShouldBeOfType<BatchCanceledException>();
            else _results[2].Error.ShouldBeOfType<ServiceBusException>();
            _sender.Attempted.Count.ShouldBe(expected == BatchStatus.Unattempted ? 1 : 2);
            _results.Select(r => r.Index).ShouldBe(Enumerable.Range(0, _commands.Length));
            _results.Select(r => r.MessageId).ShouldBe(_commands.Select(c => c.Metadata.MessageId));
            _results.Select(r => r.Status).ShouldBe(new[] { BatchStatus.Confirmed, BatchStatus.Confirmed, expected, expected, BatchStatus.Unattempted });
        }

        public void Dispose()
        {
            _attempts.Dispose();
            _metrics.Meter.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class BatchSender : ServiceBusSender
    {
        public const int Size = 256;
        private readonly Dictionary<ServiceBusMessageBatch, List<ServiceBusMessage>> _groups = new();
        public List<List<ServiceBusMessage>> Attempted { get; } = new();
        public override string EntityPath => "orders";
        public string? Oversized { get; set; }
        public Action<int>? OnCreate { get; set; }
        public Action<int>? OnSend { get; set; }

        public override ValueTask<ServiceBusMessageBatch> CreateMessageBatchAsync(CancellationToken cancellationToken = default)
        {
            OnCreate?.Invoke(_groups.Count);
            var messages = new List<ServiceBusMessage>();
            var group = ServiceBusModelFactory.ServiceBusMessageBatch(Size, messages, new CreateMessageBatchOptions(),
                message => message.MessageId != Oversized && messages.Count < 2);
            _groups.Add(group, messages);
            return ValueTask.FromResult(group);
        }

        public override Task SendMessagesAsync(ServiceBusMessageBatch messageBatch, CancellationToken cancellationToken = default)
        {
            Attempted.Add(_groups[messageBatch]);
            OnSend?.Invoke(Attempted.Count - 1);
            return Task.CompletedTask;
        }
    }
}
