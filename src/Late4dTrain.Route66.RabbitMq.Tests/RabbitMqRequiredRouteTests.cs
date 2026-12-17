using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;
using TestStack.BDDfy;
using Proxy = Late4dTrain.Route66.RabbitMq.Tests.RabbitMqChannelLifecycleTests.Proxy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqRequiredRouteTests
{
    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public async Task RequiredPublishingPreservesTheOriginalReturn(bool required, bool scheduled, Guid id)
    {
        await using var fixture = new Scenario();
        this.Given(_ => fixture.GivenAnEventRoute(required))
            .When(_ => fixture.WhenPublishingToNoQueues(scheduled, id))
            .Then(_ => fixture.ThenOnlyRequiredEventsWereReturned(required))
            .BDDfy();
    }

    private sealed record Ready(Guid Id) : IEvent;

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly PublishException _returned = new(1, true);
        private RabbitMqConnection _broker = null!;
        private RabbitMqEventTransport _transport = null!;
        private Exception? _error;
        private bool? _mandatory;

        public void GivenAnEventRoute(bool required)
        {
            var options = new Route66RabbitMqOptions();
            var builder = options.Publish<Ready>();
            if (required)
            {
                builder.RequireRoute();
            }
            builder.To("orders", "ready");
            var snapshot = options.Snapshot();
            builder.RequireRoute();
            var route = snapshot.EventRoutes.Single();
            route.RequireRoute.ShouldBe(required);

            var channel = Proxy.For<IChannel>((method, args) =>
            {
                if (method == nameof(IAsyncDisposable.DisposeAsync))
                {
                    return ValueTask.CompletedTask;
                }
                method.ShouldBe(nameof(IChannel.BasicPublishAsync));
                _mandatory = (bool)args[2]!;
                return _mandatory.Value ? ValueTask.FromException(_returned) : ValueTask.CompletedTask;
            });
            var connection = Proxy.For<IConnection>((method, _) => method switch
            {
                nameof(IConnection.CreateChannelAsync) => Task.FromResult(channel),
                nameof(IConnection.CloseAsync) => Task.CompletedTask,
                nameof(IAsyncDisposable.DisposeAsync) => ValueTask.CompletedTask,
                _ => throw new InvalidOperationException(method)
            });
            _broker = new RabbitMqConnection(Proxy.For<IConnectionFactory>((_, _) => Task.FromResult(connection)));
            var factory = new MessageEnvelopeFactory(new Uri("urn:orders"));
            var serializer = new SystemTextJsonMessageSerializer();
            _transport = required
                ? new RabbitMqEventTransport(_broker, route.ExchangeName, route.RoutingKey, factory, serializer, null, null, route.RequireRoute)
                : new RabbitMqEventTransport(_broker, route.ExchangeName, route.RoutingKey, factory, serializer);
        }

        public async Task WhenPublishingToNoQueues(bool scheduled, Guid id)
        {
            _error = await Record.ExceptionAsync(() => scheduled
                ? _transport.SchedulePublishAsync(new Ready(id), DateTimeOffset.UtcNow.AddMinutes(1))
                : _transport.PublishAsync(new Ready(id)));
        }

        public void ThenOnlyRequiredEventsWereReturned(bool required)
        {
            _mandatory.ShouldBe(required);
            if (required)
            {
                _error.ShouldBeOfType<PublishException>().ShouldBeSameAs(_returned);
            }
            else
            {
                _error.ShouldBeNull();
            }
        }

        public ValueTask DisposeAsync() => _broker.DisposeAsync();
    }
}
