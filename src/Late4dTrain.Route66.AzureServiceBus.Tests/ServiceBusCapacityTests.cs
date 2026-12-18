using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusFluentReceiveTests;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public sealed class ServiceBusCapacityTests
{
    [Theory]
    [InlineAutoData("MaxConcurrentMessages", "0")]
    [InlineAutoData("PrefetchCount", "-1")]
    [InlineAutoData("PrefetchCount", "65536")]
    [InlineAutoData("Capacity:MaxInFlight", "0")]
    [InlineAutoData("Capacity:QueueLimit", "-1")]
    [InlineAutoData("QueryLimits:MaxPending", "0")]
    [InlineAutoData("QueryLimits:MaxPending", "65537")]
    [InlineAutoData("QueryLimits:TotalTimeout", "00:00:00")]
    [InlineAutoData("QueryLimits:ShutdownTimeout", "2.00:00:00")]
    public async Task InvalidLimitsFailDuringRegistration(string setting, string value, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenASetting(setting, value))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenTheSettingShouldBeRejected(setting))
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("PrefetchCount")]
    [InlineAutoData("MaxConcurrentMessages")]
    public async Task ObjectValuesCannotSilentlyDisableNumericLimits(string setting, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnObjectInsteadOfALimit(setting))
            .When(_ => fixture.WhenRegistering())
            .Then(_ => fixture.ThenTheConfigurationShouldBeRejected(setting))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task PrefetchAndCapacityAreFrozenAtRegistration(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenALimitedRegistration())
            .When(_ => fixture.WhenMutatingTheRetainedOptions())
            .Then(_ => fixture.ThenBothProcessorsUseTheOriginalPrefetchAsync())
            .And(_ => fixture.AndCommandsAndBatchesShareAdmissionBeforeSerializationAsync())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(ServiceBusFailureReason.ServiceBusy, true)]
    [InlineAutoData(ServiceBusFailureReason.ServiceTimeout, true)]
    [InlineAutoData(ServiceBusFailureReason.ServiceCommunicationProblem, true)]
    [InlineAutoData(ServiceBusFailureReason.MessagingEntityNotFound, false)]
    [InlineAutoData(ServiceBusFailureReason.MessageSizeExceeded, false)]
    public async Task OnlyTransientSenderFailuresOpenTheCircuit(ServiceBusFailureReason reason, bool opens, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAFailingSender(reason))
            .When(_ => fixture.WhenSendingAsync())
            .Then(_ => fixture.ThenOnlyTransientFailuresShouldBlockTheNextSendAsync(opens))
            .And(_ => fixture.AndOnlyThrottlingWasCounted(reason))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task QueryAdmissionEndsBeforeWaitingForAnAnswer(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAQueryDestination())
            .When(_ => fixture.WhenQueryingASaturatedDestinationAsync())
            .Then(_ => fixture.ThenReleasingOnePermitAllowsTheQueryAndAnotherSendAsync())
            .BDDfy();
    }

    private sealed record ChangeOrder : ICommand;

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly Dictionary<string, string?> _settings = new()
        {
            ["ConnectionString"] = ConnectionString,
            ["MaxConcurrentMessages"] = "4",
            ["PrefetchCount"] = "7",
            ["Capacity:MaxInFlight"] = "1",
            ["Capacity:QueueLimit"] = "0",
            ["QueryLimits:MaxPending"] = "5",
            ["QueryLimits:TotalTimeout"] = "00:00:03",
            ["QueryLimits:ShutdownTimeout"] = "00:00:02"
        };
        private readonly MessageEnvelopeFactory _factory = new(new Uri("urn:orders"));
        private readonly RecordingServiceBusSender _sender = new(id.ToString());
        private readonly BlockingSerializer _serializer = new();
        private readonly Route66Metrics _metrics = new();
        private ServiceProvider? _provider;
        private Route66AzureServiceBusOptions _original = null!;
        private Route66AzureServiceBusOptions _snapshot = null!;
        private Exception? _error;
        private DestinationGate? _gate;
        private ServiceBusCommandTransport _commands = null!;
        private ServiceBusQueryTransport _queries = null!;
        private ServiceBusClient? _client;
        private UnstartedSessionProcessor? _processor;
        private ServiceBusAnswerReceiver? _answers;
        private MetricCollector<long>? _throttled;

        public void GivenASetting(string setting, string value) => _settings[setting] = value;

        public void GivenAnObjectInsteadOfALimit(string setting)
        {
            _settings.Remove(setting);
            _settings[setting + ":Value"] = "8";
        }

        public void GivenALimitedRegistration() => WhenRegistering();

        public void WhenRegistering()
        {
            var section = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
            var services = new ServiceCollection();
            _error = Record.Exception(() => services.AddRoute66(routes => routes.UseAzureServiceBus(section, options =>
            {
                _original = options;
                options.Serializer = _serializer;
                options.Send<PlaceOrder>().To("orders");
                options.Send<ChangeOrder>().To("ORDERS");
                options.Publish<OrderPlaced>().To("notices");
            })));
            if (_error is not null) return;
            _snapshot = _original.Snapshot();
            _provider = services.BuildServiceProvider();
        }

        public void ThenTheSettingShouldBeRejected(string setting) =>
            _error.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe(setting.Split(':').Last());

        public void ThenTheConfigurationShouldBeRejected(string setting) =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain(setting);

        public void WhenMutatingTheRetainedOptions()
        {
            _error.ShouldBeNull();
            _original.PrefetchCount = 99;
            _original.Capacity!.MaxInFlight = 99;
            _original.QueryLimits!.MaxPending = 50;
        }

        public async Task ThenBothProcessorsUseTheOriginalPrefetchAsync()
        {
            var cache = _provider!.GetRequiredService<ServiceBusClientCache>();
            await using var ordinary = cache.CreateProcessor(_snapshot, "orders", null, _snapshot.MaxConcurrentMessages);
            await using var sessions = cache.CreateEventSessionProcessor(_snapshot, "notices", "board", _snapshot.MaxConcurrentMessages);
            ordinary.PrefetchCount.ShouldBe(7);
            sessions.PrefetchCount.ShouldBe(7);
            ordinary.MaxConcurrentCalls.ShouldBe(4);
            sessions.MaxConcurrentSessions.ShouldBe(4);
            sessions.MaxConcurrentCallsPerSession.ShouldBe(1);
            _snapshot.Capacity!.MaxInFlight.ShouldBe(1);
            _snapshot.QueryLimits!.MaxPending.ShouldBe(5);
            _snapshot.QueryLimits.TotalTimeout.ShouldBe(TimeSpan.FromSeconds(3));
            _snapshot.QueryLimits.ShutdownTimeout.ShouldBe(TimeSpan.FromSeconds(2));
            var plain = new Route66AzureServiceBusOptions { ConnectionString = ConnectionString };
            cache.GetClient(_snapshot).ShouldBeSameAs(cache.GetClient(plain));
            var receiver = cache.GetAnswerReceiver(_snapshot, "answers", null, _metrics);
            cache.GetAnswerReceiver(_snapshot, "answers", null, _metrics).ShouldBeSameAs(receiver);
            cache.GetAnswerReceiver(_snapshot.Snapshot(), "answers", null, _metrics).ShouldNotBeSameAs(receiver);
            cache.GetAnswerReceiver(plain, "answers", null, _metrics).ShouldNotBeSameAs(receiver);
            cache.GetAnswerReceiver(plain.Snapshot(), "answers", null, _metrics)
                .ShouldBeSameAs(cache.GetAnswerReceiver(plain, "answers", null, _metrics));
        }

        public async Task AndCommandsAndBatchesShareAdmissionBeforeSerializationAsync()
        {
            var provider = _provider!;
            var commands = provider.GetRequiredService<ICommandRouter>();
            var batches = provider.GetRequiredService<IBatchRouter>();
            using var cancellation = new CancellationTokenSource();
            var first = commands.SendAsync(new PlaceOrder(), cancellation.Token);
            try
            {
                await _serializer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var error = await Assert.ThrowsAsync<BrokerOverloadedException>(() =>
                    batches.SendBatchAsync(new[] { new BatchItem<ChangeOrder>(new ChangeOrder()) }));
                error.Reason.ShouldBe("queue_full");
                await Assert.ThrowsAsync<BrokerOverloadedException>(() =>
                    commands.ScheduleSendAsync(new ChangeOrder(), DateTimeOffset.UtcNow.AddDays(1)));
                await Assert.ThrowsAsync<MessageInterceptedException>(() =>
                    provider.GetRequiredService<IEventRouter>().PublishAsync(new OrderPlaced()));
            }
            finally
            {
                cancellation.Cancel();
            }
            await Assert.ThrowsAsync<TaskCanceledException>(() => first);
            await Assert.ThrowsAsync<MessageInterceptedException>(() => commands.SendAsync(new ChangeOrder()));
            var cache = provider.GetRequiredService<ServiceBusClientCache>();
            await cache.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => cache.GetGate(_snapshot, "orders"));
            Assert.Throws<ObjectDisposedException>(() => cache.GetClient(_snapshot));
        }

        private void CreateGate()
        {
            var options = new BrokerCapacityOptions { MaxInFlight = 1, QueueLimit = 0, FailureThreshold = 1 };
            _gate = new DestinationGate("servicebus", _sender.EntityPath, options, _metrics, TimeProvider.System);
            _commands = new ServiceBusCommandTransport(_sender, _factory, new SystemTextJsonMessageSerializer(), null, _metrics, _gate);
        }

        public void GivenAFailingSender(ServiceBusFailureReason reason)
        {
            CreateGate();
            _throttled = new MetricCollector<long>(_metrics.Meter, "route66.broker.throttled");
            _sender.FailWith = new ServiceBusException("Failed", reason);
        }

        public async Task WhenSendingAsync() => _error = await Record.ExceptionAsync(() => _commands.SendAsync(new PlaceOrder()));

        public async Task ThenOnlyTransientFailuresShouldBlockTheNextSendAsync(bool opens)
        {
            _error.ShouldBeSameAs(_sender.FailWith);
            _sender.FailWith = null;
            if (opens)
            {
                using var attempts = new MetricCollector<long>(_metrics.Meter, "messaging.client.sent.messages");
                var rejection = await Assert.ThrowsAsync<BrokerOverloadedException>(() => _commands.SendAsync(new PlaceOrder()));
                rejection.Reason.ShouldBe("circuit_open");
                await Assert.ThrowsAsync<BrokerOverloadedException>(() => _commands.ScheduleSendAsync(new PlaceOrder(), DateTimeOffset.UtcNow.AddHours(1)));
                _sender.SentMessages.ShouldBeEmpty();
                attempts.GetMeasurementSnapshot().ShouldBeEmpty();
            }
            else
            {
                await _commands.SendAsync(new PlaceOrder());
                _sender.SentMessages.ShouldHaveSingleItem();
            }
        }

        public void AndOnlyThrottlingWasCounted(ServiceBusFailureReason reason) =>
            _throttled!.GetMeasurementSnapshot().Sum(m => m.Value).ShouldBe(reason == ServiceBusFailureReason.ServiceBusy ? 1 : 0);

        public void GivenAQueryDestination()
        {
            CreateGate();
            _client = new ServiceBusClient(ConnectionString);
            _processor = new UnstartedSessionProcessor(_client, "replies");
            _answers = new ServiceBusAnswerReceiver(_processor, id.ToString(), new PendingQueries());
            _queries = new ServiceBusQueryTransport(_sender, _answers, _factory, new SystemTextJsonMessageSerializer(),
                TimeSpan.FromSeconds(30), null, _metrics, _gate);
        }

        public async Task WhenQueryingASaturatedDestinationAsync()
        {
            using var held = await _gate!.EnterAsync(default);
            await Assert.ThrowsAsync<BrokerOverloadedException>(() => _queries.QueryAsync<FindOrder, int>(new FindOrder()));
            _processor!.StartCount.ShouldBe(0);
            _sender.SentMessages.ShouldBeEmpty();
        }

        public async Task ThenReleasingOnePermitAllowsTheQueryAndAnotherSendAsync()
        {
            await _answers!.EnsureStartedAsync();
            using var cancellation = new CancellationTokenSource();
            var query = _queries.QueryAsync<FindOrder, int>(new FindOrder(), cancellation.Token);
            try
            {
                _sender.SentMessages.ShouldHaveSingleItem();
                _processor!.StartCount.ShouldBe(1);
                await _commands.SendAsync(new PlaceOrder());
                _sender.SentMessages.Count.ShouldBe(2);
                query.IsCompleted.ShouldBeFalse();
            }
            finally
            {
                cancellation.Cancel();
            }
            await Assert.ThrowsAsync<OperationCanceledException>(() => query);
        }

        public async ValueTask DisposeAsync()
        {
            if (_answers is not null) await _answers.DisposeAsync();
            if (_client is not null) await _client.DisposeAsync();
            if (_provider is not null) await _provider.DisposeAsync();
            _gate?.Dispose();
            _throttled?.Dispose();
            _metrics.Meter.Dispose();
        }
    }

    private sealed class BlockingSerializer : IMessageSerializer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ContentType => "application/json";
        public async Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
        {
            if (message is PlaceOrder)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            throw new MessageInterceptedException(message);
        }

        public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
