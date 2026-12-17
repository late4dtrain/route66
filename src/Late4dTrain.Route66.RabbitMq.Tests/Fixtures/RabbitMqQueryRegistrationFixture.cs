using System.Text;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

public class RabbitMqQueryRegistrationFixture
{
    private const string ConnectionString = "amqp://route66:route66@route66-tests.invalid:5672/";

    private readonly ServiceCollection _services = new();
    private IConfiguration? _configuration;
    private ServiceProvider? _serviceProvider;
    private Action? _action;

    public void GivenAnApplicationThatQueriesOneQueueAndAnswersFromAnother()
    {
        _services.AddTransient<IQueryHandler<GetMenu, IReadOnlyList<string>>, GetMenuHandler>();
        _services.AddRoute66(route66Options => route66Options.UseRabbitMq(ConnectionString, rabbitMq =>
        {
            rabbitMq.Query<GetDinner>().To("kitchen-queries");
            rabbitMq.Receive<GetMenu>().From("bar-queries");
        }).EnsureCreated());
    }

    public void GivenAppSettings(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    public void WhenACommandIsRoutedAsAQuery()
    {
        _action = () => _services.AddRoute66(route66Options =>
            route66Options.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Query<MakeDinner>().To("kitchen-queries")));
    }

    public void WhenAQueryWithoutAHandlerIsReceived()
    {
        _action = () => _services.AddRoute66(route66Options =>
            route66Options.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<GetDinner>().From("kitchen-queries")));
    }

    public void WhenAMessageThatIsntACommandEventOrQueryIsReceived()
    {
        _action = () => _services.AddRoute66(route66Options =>
            route66Options.UseRabbitMq(ConnectionString, rabbitMq => rabbitMq.Receive<Note>().From("notes")));
    }

    public void WhenAQueryIsRoutedWithAZeroTimeout()
    {
        _action = () => _services.AddRoute66(route66Options => route66Options.UseRabbitMq(ConnectionString, rabbitMq =>
        {
            rabbitMq.QueryTimeout = TimeSpan.Zero;
            rabbitMq.Query<GetDinner>().To("kitchen-queries");
        }));
    }

    public void WhenBuildingTheServiceProvider()
    {
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenAddingRoute66FromConfiguration()
    {
        _services.AddTransient<IQueryHandler<GetMenu, IReadOnlyList<string>>, GetMenuHandler>();
        _action = () => _services.AddRoute66(_configuration!, route66 => route66.UseRabbitMq());
    }

    public void WhenRoute66IsAddedFromConfiguration()
    {
        WhenAddingRoute66FromConfiguration();
        _action!();
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    public void ThenEnsureCreatedShouldDeclareBothQueues()
    {
        _serviceProvider!.GetServices<RabbitMqEntities>().ShouldHaveSingleItem().QueueNames.ShouldBe(new[] { "kitchen-queries", "bar-queries" }, ignoreOrder: true);
    }

    public void ThenTheAnsweringQueueShouldHaveAReceiveLoop()
    {
        _serviceProvider!.GetServices<RabbitMqReceiveLoop>().ShouldHaveSingleItem();
    }

    [MessageType("com.late4dtrain.queries.dinner.get.v1")]
    public sealed record GetDinner(Guid DinnerId) : IQuery<string>;

    [MessageType("com.late4dtrain.queries.menu.get.v1")]
    public sealed record GetMenu : IQuery<IReadOnlyList<string>>;

    [MessageType("com.late4dtrain.queries.dinner.make.v1")]
    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record Note(string Text) : IMessage;

    public sealed class GetMenuHandler : IQueryHandler<GetMenu, IReadOnlyList<string>>
    {
        public Task<IReadOnlyList<string>> HandleAsync(IQueryContext<GetMenu> context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<string>>(new[] { "Negroni" });
        }
    }
}
