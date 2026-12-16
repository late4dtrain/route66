using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqConfigurationFixture
{
    private readonly ServiceCollection _services = new();
    private IConfiguration? _configuration;
    private ServiceProvider? _serviceProvider;
    private Action? _action;

    public void GivenAppSettings(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    public void WhenRoute66IsAddedFromConfiguration()
    {
        WhenAddingRoute66FromConfiguration();
        _action!();
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenAddingRoute66FromConfiguration()
    {
        _services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        _services.AddTransient<IEventHandler<TableBooked>, TableBookedHandler>();
        _action = () => _services.AddRoute66(_configuration!, route66 => route66.UseRabbitMq());
    }

    public void ThenEnsureCreatedShouldDeclareTheConfiguredQueuesExchangesAndBindings()
    {
        var entities = _serviceProvider!.GetServices<RabbitMqEntities>().ShouldHaveSingleItem();

        entities.QueueNames.ShouldBe(new[] { "make-dinner", "kitchen-dinner-events", "kitchen-table-events" }, ignoreOrder: true);
        entities.ExchangeNames.ShouldBe(new[] { "dinner-events", "table-events" }, ignoreOrder: true);
        entities.Bindings.ShouldBe(new[]
        {
            ("kitchen-dinner-events", "dinner-events", "dinner.ready"),
            ("kitchen-table-events", "table-events", "#")
        }, ignoreOrder: true);
    }

    public void ThenThereShouldBeAReceiveLoopPerQueue()
    {
        _serviceProvider!.GetServices<RabbitMqReceiveLoop>().Count().ShouldBe(3);
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    [MessageType("com.late4dtrain.configured.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    [MessageType("com.late4dtrain.configured.dinner.ready.v1")]
    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    [MessageType("com.late4dtrain.configured.table.booked.v1")]
    public sealed record TableBooked(Guid TableId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class TableBookedHandler : IEventHandler<TableBooked>
    {
        public Task HandleAsync(IMessageContext<TableBooked> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
