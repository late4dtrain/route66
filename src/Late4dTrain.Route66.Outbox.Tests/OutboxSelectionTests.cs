using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxSelectionTests
{
    [Theory]
    [InlineAutoData(typeof(PlaceOrder))]
    [InlineAutoData(typeof(OrderPlaced))]
    public void OnlyTheSelectedContractResolvesTheOutboxStore(Type selected, Guid orderId, SelectionFixture fixture)
    {
        this.Given(_ => fixture.GivenAnUnavailableOutboxFor(selected))
            .When(_ => fixture.WhenDispatchingTheCommandAndEvent(orderId))
            .Then(_ => fixture.ThenTheUnselectedHandlerShouldRunWithoutTheStore(orderId))
            .And(_ => fixture.ThenTheSelectedDeliveryShouldFailAtTheStoreFactory())
            .BDDfy();
    }

    public sealed record PlaceOrder(Guid Id) : ICommand;
    public sealed record OrderPlaced(Guid Id) : IEvent;

    public sealed class SelectionFixture : ICommandHandler<PlaceOrder>, IEventHandler<OrderPlaced>
    {
        private readonly ServiceCollection _services = new();
        private readonly IOException _unavailable = new("Outbox unavailable.");
        private readonly List<(Type Contract, Guid Id)> _handled = new();
        private int _factoryCalls;
        private bool _selectCommand;
        private Exception? _commandError;
        private Exception? _eventError;

        public void GivenAnUnavailableOutboxFor(Type selected)
        {
            _selectCommand = selected == typeof(PlaceOrder);
            _services.AddSingleton<ICommandHandler<PlaceOrder>>(this);
            _services.AddSingleton<IEventHandler<OrderPlaced>>(this);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Send<PlaceOrder>();
                    direct.Publish<OrderPlaced>();
                });
                routes.UseOutbox(outbox =>
                {
                    if (_selectCommand)
                    {
                        outbox.For<PlaceOrder>();
                    }
                    else
                    {
                        outbox.For<OrderPlaced>();
                    }

                    outbox.UseStore(_ =>
                    {
                        _factoryCalls++;
                        throw _unavailable;
                    });
                });
            });
        }

        public async Task WhenDispatchingTheCommandAndEvent(Guid orderId)
        {
            await using var provider = _services.BuildServiceProvider(validateScopes: true);
            var router = provider.GetRequiredService<IRoute66Router>();
            _commandError = await Record.ExceptionAsync(() => router.SendAsync(new PlaceOrder(orderId)));
            _eventError = await Record.ExceptionAsync(() => router.PublishAsync(new OrderPlaced(orderId)));
        }

        public void ThenTheUnselectedHandlerShouldRunWithoutTheStore(Guid orderId)
        {
            (_selectCommand ? _eventError : _commandError).ShouldBeNull();
            _handled.ShouldHaveSingleItem().ShouldBe((_selectCommand ? typeof(OrderPlaced) : typeof(PlaceOrder), orderId));
        }

        public void ThenTheSelectedDeliveryShouldFailAtTheStoreFactory()
        {
            (_selectCommand ? _commandError : _eventError).ShouldBeSameAs(_unavailable);
            _factoryCalls.ShouldBe(1);
        }

        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
        {
            _handled.Add((typeof(PlaceOrder), context.Message.Id));
            return Task.CompletedTask;
        }

        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken token)
        {
            _handled.Add((typeof(OrderPlaced), context.Message.Id));
            return Task.CompletedTask;
        }
    }
}
