using System.Collections.Concurrent;
using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

[Trait("Category", "Integration")]
public class ServiceBusEndpointNamespaceTests
{
    [ServiceBusNamespaceTheory]
    [AutoData]
    public async Task NamedSessionSubscribersReceiveOnlyMatchingVersionsInOrder(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenTwoSessionSubscriptions())
            .When(_ => fixture.WhenAnOldPublisherAndANewPublisherShareAStream())
            .Then(_ => fixture.ThenTheBoardGetsBothVersionsAndMailGetsOnlyTheCurrentOne())
            .BDDfy();
    }

    [MessageType("ready.bus.v2")]
    public sealed record Ready(int Value) : IEvent;

    [MessageType("ready.bus.v1")]
    public sealed record Earlier(int Value) : IEvent;

    private sealed class Projection(int expected) : IEventHandler<Ready>
    {
        public readonly ConcurrentQueue<(int Value, MessageMetadata Metadata)> Received = new();
        public readonly TaskCompletionSource Processed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HandleAsync(IMessageContext<Ready> context, CancellationToken token)
        {
            Received.Enqueue((context.Message.Value, ((IMessageMetadataContext)context).Metadata));
            if (Received.Count >= expected) Processed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable
    {
        private readonly string _settings = Environment.GetEnvironmentVariable(ServiceBusNamespaceTheoryAttribute.ConnectionStringVariable)!;
        private readonly string _topic = $"route66-board-{id:N}";
        private readonly Projection _board = new(2);
        private readonly Projection _mail = new(1);
        private readonly DateTimeOffset _occurred = DateTimeOffset.UnixEpoch.AddDays(18000);
        private ServiceProvider? _provider;
        private ServiceBusAdministrationClient? _admin;
        private ServiceBusReceiveLoop[] _loops = Array.Empty<ServiceBusReceiveLoop>();
        private string _firstId = null!;

        public async Task GivenTwoSessionSubscriptions()
        {
            var services = new ServiceCollection();
            services.AddRoute66(routes =>
            {
                routes.Source = new Uri("urn:orders");
                routes.EventContract<Ready>("board", c =>
                {
                    c.Alias("ready.bus.v1");
                    c.Subject("dinner");
                });
                routes.EventContract<Ready>("mail", c => c.Subject("dinner"));
                routes.UseAzureServiceBus(_settings, bus =>
                {
                    bus.Publish<Ready>().UseSessions().To(_topic);
                    bus.Receive<Ready>().UseSessions().Endpoint("board").WithHandler(_ => _board)
                        .RequireHandler().From(_topic, "board");
                    bus.Receive<Ready>().UseSessions().Endpoint("mail").WithHandler(_ => _mail)
                        .RequireHandler().From(_topic, "mail");
                }).EnsureCreated();
            });
            _provider = services.BuildServiceProvider(validateScopes: true);
            _admin = new ServiceBusAdministrationClient(_settings);
            await _provider.EnsureServiceBusEntitiesCreatedAsync();
            _loops = _provider.GetServices<ServiceBusReceiveLoop>().ToArray();
            _loops.Length.ShouldBe(2);
            foreach (var loop in _loops) await loop.StartAsync();
        }

        public async Task WhenAnOldPublisherAndANewPublisherShareAStream()
        {
            await using var client = new ServiceBusClient(_settings);
            await using var sender = client.CreateSender(_topic);
            using (MessageScope.BeginEvent(new EventMetadata(_occurred, "dinner", streamKey: "order-7", sequence: 1)))
            {
                var first = await new MessageEnvelopeFactory(new Uri("urn:orders"))
                    .CreateAsync(new Earlier(1), new SystemTextJsonMessageSerializer());
                _firstId = first.Id;
                var sent = ServiceBusMessageFactory.Create(first);
                sent.SessionId = "order-7";
                await sender.SendMessageAsync(sent);
            }
            var router = _provider!.GetRequiredService<IRoute66Router>();
            using (MessageScope.BeginEvent(new EventMetadata(_occurred, "lunch", streamKey: "order-7", sequence: 2)))
                await router.PublishAsync(new Ready(2));
            using (MessageScope.BeginEvent(new EventMetadata(_occurred, "dinner", streamKey: "order-7", sequence: 3)))
                await router.PublishAsync(new Ready(3));
            await Task.WhenAll(_board.Processed.Task, _mail.Processed.Task).WaitAsync(TimeSpan.FromSeconds(40));
            foreach (var loop in _loops) await loop.StopAsync();
        }

        public void ThenTheBoardGetsBothVersionsAndMailGetsOnlyTheCurrentOne()
        {
            _board.Received.Select(row => row.Value).ShouldBe(new[] { 1, 3 });
            _board.Received.First().Metadata.MessageId.ShouldBe(_firstId);
            _board.Received.First().Metadata.WireType.ShouldBe("ready.bus.v1");
            _board.Received.All(row => row.Metadata.Endpoint == "board" && row.Metadata.Event.StreamKey == "order-7" &&
                row.Metadata.Event.Sequence == row.Value && row.Metadata.Event.OccurredAt == _occurred).ShouldBeTrue();
            var notification = _mail.Received.ShouldHaveSingleItem();
            notification.Value.ShouldBe(3);
            notification.Metadata.Endpoint.ShouldBe("mail");
            notification.Metadata.MessageId.ShouldBe(_board.Received.Last().Metadata.MessageId);
        }

        public async ValueTask DisposeAsync()
        {
            if (_provider is not null) await _provider.DisposeAsync();
            if (_admin is null || !(await _admin.TopicExistsAsync(_topic)).Value) return;
            try
            {
                await _admin.DeleteTopicAsync(_topic);
            }
            catch (ServiceBusException)
            {
                if ((await _admin.TopicExistsAsync(_topic)).Value) throw;
            }
        }
    }
}
