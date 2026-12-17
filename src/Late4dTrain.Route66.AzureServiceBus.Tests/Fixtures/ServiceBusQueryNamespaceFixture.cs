using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// A kitchen that answers GetDinner from its queue, and a front of house that asks, on a real namespace. Each creates what
// it uses, and the queues are deleted afterwards.
public class ServiceBusQueryNamespaceFixture
{
    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(ServiceBusNamespaceTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queryQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly string _answerQueueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly List<ServiceProvider> _applications = new();
    private readonly List<DinnerView?> _results = new();
    private ServiceProvider? _frontOfHouse;
    private Exception? _failure;

    public void GivenAKitchenThatAnswersGetDinnerFromAQueueItCreates()
        => GivenAKitchenThatAnswersGetDinnerFromAQueueItCreates(false);

    public void GivenAKitchenThatAnswersGetDinnerFromAQueueItCreates(bool restricted)
    {
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
        Start(services, "https://late4dtrain.com/kitchen", serviceBus =>
        {
            if (restricted) serviceBus.Replies = ServiceBusQueryReplies.Allow([_answerQueueName]);
            serviceBus.Receive<GetDinner>().From(_queryQueueName);
        });
    }

    public void GivenAFrontOfHouseThatQueriesItWithAnAnswerQueueItCreates()
    {
        _frontOfHouse = Start(new ServiceCollection(), "https://late4dtrain.com/front-of-house", serviceBus =>
        {
            serviceBus.AnswerQueue = _answerQueueName;
            serviceBus.QueryTimeout = TimeSpan.FromSeconds(30);
            serviceBus.Query<GetDinner>().To(_queryQueueName);
        });
    }

    public void WhenTheFrontOfHouseAsksForTwoDinnersOneAfterTheOther()
    {
        Ask(new GetDinner(Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d"), KitchenClosed: false));
        Ask(new GetDinner(Guid.Parse("1b2c3d4e-5f6a-4b7c-8d9e-0f1a2b3c4d5e"), KitchenClosed: false));
    }

    public void WhenTheFrontOfHouseAsksWhileTheKitchenIsClosed()
    {
        Ask(new GetDinner(Guid.NewGuid(), KitchenClosed: true));
    }

    public void ThenItShouldGetBothDinners()
    {
        WithCleanUp(() =>
        {
            _failure.ShouldBeNull();
            _results.ShouldBe(new[]
        {
            new DinnerView(Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d"), "Risotto"),
            new DinnerView(Guid.Parse("1b2c3d4e-5f6a-4b7c-8d9e-0f1a2b3c4d5e"), "Risotto")
        });
        }, keepEntities: true);
    }

    public void ThenTheAnswerQueueShouldRequireSessions()
    {
        WithCleanUp(() =>
        {
            QueueProperties answerQueue = new ServiceBusAdministrationClient(_connectionString).GetQueueAsync(_answerQueueName).GetAwaiter().GetResult();
            answerQueue.RequiresSession.ShouldBeTrue();
        });
    }

    public void ThenItShouldFailWithTheKitchensError()
    {
        WithCleanUp(() =>
        {
            var exception = _failure.ShouldBeOfType<QueryFailedException>();
            exception.ErrorType.ShouldBe(typeof(InvalidOperationException).FullName);
            exception.ErrorMessage.ShouldBe("The kitchen is closed.");
        });
    }

    private void Ask(GetDinner query)
    {
        try
        {
            _results.Add(_frontOfHouse!.GetRequiredService<IQueryRouter>().QueryAsync<GetDinner, DinnerView?>(query).GetAwaiter().GetResult());
        }
        catch (Exception exception)
        {
            _failure = exception;
        }
    }

    private ServiceProvider Start(IServiceCollection services, string source, Action<Route66AzureServiceBusOptions> configureServiceBus)
    {
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri(source);
            route66Options.MessageTypePrefix = "com.late4dtrain.tests";
            route66Options.UseAzureServiceBus(_connectionString, configureServiceBus).EnsureCreated();
        });

        var serviceProvider = services.BuildServiceProvider();
        _applications.Add(serviceProvider);
        foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        return serviceProvider;
    }

    // Stops the applications and deletes the queues once the assertion has run, whether or not it passed, unless a later
    // step still needs them.
    private void WithCleanUp(Action assert, bool keepEntities = false)
    {
        try
        {
            assert();
        }
        catch
        {
            CleanUp();
            throw;
        }

        if (!keepEntities)
        {
            CleanUp();
        }
    }

    private void CleanUp()
    {
        foreach (var serviceProvider in _applications)
        {
            foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
            {
                hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _applications.Clear();
        var administrationClient = new ServiceBusAdministrationClient(_connectionString);
        foreach (var queueName in new[] { _queryQueueName, _answerQueueName })
        {
            if (administrationClient.QueueExistsAsync(queueName).GetAwaiter().GetResult())
            {
                administrationClient.DeleteQueueAsync(queueName).GetAwaiter().GetResult();
            }
        }
    }

    public sealed record GetDinner(Guid DinnerId, bool KitchenClosed) : IQuery<DinnerView?>;

    public sealed record DinnerView(Guid DinnerId, string Dish);

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, DinnerView?>
    {
        public Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            if (context.Query.KitchenClosed)
            {
                throw new InvalidOperationException("The kitchen is closed.");
            }

            return Task.FromResult<DinnerView?>(new DinnerView(context.Query.DinnerId, "Risotto"));
        }
    }
}
