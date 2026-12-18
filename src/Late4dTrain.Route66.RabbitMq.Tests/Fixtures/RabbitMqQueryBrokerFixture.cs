using System.Collections.Concurrent;
using System.Diagnostics;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests.Fixtures;

// Two applications on one broker: a kitchen that answers GetDinner from its queue, and a front of house that asks.
public class RabbitMqQueryBrokerFixture
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);
    private static readonly Guid DinnerId = Guid.Parse("8a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private readonly string _connectionString =
        Environment.GetEnvironmentVariable(RabbitMqBrokerTheoryAttribute.ConnectionStringVariable) ?? string.Empty;

    private readonly string _queueName = $"route66-tests-{Guid.NewGuid():N}";
    private readonly Asked _asked = new();
    private readonly List<ServiceProvider> _applications = new();
    private IConnection? _testConnection;
    private IChannel? _testChannel;
    private ServiceProvider? _frontOfHouse;
    private DinnerView?[] _results = Array.Empty<DinnerView?>();
    private Guid[] _askedFor = Array.Empty<Guid>();
    private Exception? _failure;
    private bool _stopped;

    private bool _restricted;
    private string? _orphanedRequestId;

    public void GivenAQueryWhoseReplyQueueWasRemovedBeforeDelivery()
    {
        GivenAQueueNobodyReceivesFrom();
        var answers = _queueName + "-answers";
        _testChannel!.QueueDeclareAsync(answers, durable: false, exclusive: true, autoDelete: false)
            .GetAwaiter().GetResult();
        var envelope = new MessageEnvelopeFactory(new Uri("urn:caller"))
            .CreateAsync(new GetDinner(DinnerId, false), new SystemTextJsonMessageSerializer()).GetAwaiter().GetResult();
        _orphanedRequestId = envelope.Id;
        var properties = RabbitMqMessageFactory.CreateQueryProperties(envelope, WaitLimit);
        properties.ReplyTo = answers;
        _testChannel.BasicPublishAsync(string.Empty, _queueName, true, properties, envelope.Data).GetAwaiter().GetResult();
        _testChannel.QueueDeleteAsync(answers, ifUnused: false, ifEmpty: false).GetAwaiter().GetResult();

        // With one unacknowledged delivery allowed, the next caller can only succeed after settlement.
        StartKitchen(options =>
        {
            options.StrictReplies = new() { Queues = [answers], DirectReplyTo = true };
            options.Receive<GetDinner>().From(_queueName);
        });
    }

    public void ThenEachRequestShouldHaveRunOnce()
    {
        StopApplications();
        var requests = _asked.Queries.ToArray();
        requests.Length.ShouldBe(2);
        requests[0].MessageId.ShouldBe(_orphanedRequestId);
        requests[1].MessageId.ShouldNotBe(_orphanedRequestId);
    }

    public void GivenAKitchenThatAnswersGetDinnerFromAQueue() => GivenAKitchenThatAnswersGetDinnerFromAQueue(false);

    public void GivenAKitchenThatAnswersGetDinnerFromAQueue(bool restricted)
    {
        _restricted = restricted;
        GivenAQueueNobodyReceivesFrom();
        StartKitchen(rabbitMq =>
        {
            if (restricted) rabbitMq.Replies = RabbitMqQueryReplies.Allow(directReplyTo: true);
            rabbitMq.Receive<GetDinner>().From(_queueName);
        });
    }

    public void GivenAKitchenThatAnswersGetDinnerFromAQueueFourAtATime()
    {
        GivenAQueueNobodyReceivesFrom();
        StartKitchen(rabbitMq =>
        {
            rabbitMq.MaxConcurrentMessages = 4;
            rabbitMq.Receive<GetDinner>().From(_queueName);
        });
    }

    public void GivenAKitchenThatOnlyReceivesCookDinnerFromTheQueue()
    {
        GivenAQueueNobodyReceivesFrom();
        StartKitchen(rabbitMq => rabbitMq.Receive<CookDinner>().From(_queueName));
    }

    public void GivenAQueueNobodyReceivesFrom()
    {
        var connectionFactory = new ConnectionFactory { Uri = new Uri(_connectionString) };
        _testConnection = connectionFactory.CreateConnectionAsync().GetAwaiter().GetResult();
        _testChannel = _testConnection.CreateChannelAsync().GetAwaiter().GetResult();
        _testChannel.QueueDeclareAsync(_queueName, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            ["x-expires"] = 60_000,
            ["x-queue-type"] = "quorum"
        }).GetAwaiter().GetResult();
    }

    public void GivenAFrontOfHouseThatQueriesThatQueue()
    {
        _frontOfHouse = Start(new ServiceCollection(), rabbitMq => rabbitMq.Query<GetDinner>().To(_queueName));
    }

    public void GivenAFrontOfHouseThatQueriesThatQueueWithAShortTimeout()
    {
        _frontOfHouse = Start(new ServiceCollection(), rabbitMq =>
        {
            rabbitMq.QueryTimeout = TimeSpan.FromMilliseconds(500);
            rabbitMq.Query<GetDinner>().To(_queueName);
        });
    }

    public void GivenAFrontOfHouseThatQueriesAQueueThatDoesntExist()
    {
        _frontOfHouse = Start(new ServiceCollection(), rabbitMq => rabbitMq.Query<GetDinner>().To(_queueName));
    }

    public void WhenTheFrontOfHouseAsksForADinner()
    {
        Ask(DinnerId);
    }

    public void WhenTheFrontOfHouseAsksForADinnerInAConversationBegunAtAnEntryPoint()
    {
        using (MessageScope.BeginConversation("conversation-from-request"))
        {
            Ask(DinnerId);
        }
    }

    public void WhenTheFrontOfHouseAsksForADinnerThatDoesntExist()
    {
        Ask(Guid.Empty);
    }

    public void WhenTheFrontOfHouseAsksWhileTheKitchenIsClosed()
    {
        Ask(DinnerId, kitchenClosed: true);
    }

    public void WhenTheFrontOfHouseAsksForTwentyDinnersAtOnce()
    {
        _askedFor = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var router = _frontOfHouse!.GetRequiredService<IQueryRouter>();

        _results = Task.WhenAll(_askedFor.Select(dinnerId =>
            Task.Run(() => router.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId, KitchenClosed: false))))).GetAwaiter().GetResult();
    }

    public void ThenItShouldGetTheDinner()
    {
        _failure.ShouldBeNull();
        _results.ShouldBe(new[] { new DinnerView(DinnerId, "Risotto") });
    }

    public void ThenItShouldGetNull()
    {
        _failure.ShouldBeNull();
        _results.ShouldBe(new DinnerView?[] { null });
    }

    public void ThenTheKitchensHandlerShouldHaveRunInThatConversation()
    {
        var asked = _asked.Queries.ShouldHaveSingleItem();

        asked.CorrelationId.ShouldBe("conversation-from-request");
        asked.CausationId.ShouldBeNull();
    }

    public void ThenTheKitchensHandlerShouldHaveRunOnce()
    {
        StopApplications();

        _asked.Queries.ShouldHaveSingleItem();
    }

    public void ThenItShouldFailWithTheKitchensError()
    {
        var exception = _failure.ShouldBeOfType<QueryFailedException>();

        exception.ErrorType.ShouldBe(typeof(InvalidOperationException).FullName);
        exception.ErrorMessage.ShouldBe("The kitchen is closed.");
        exception.AnsweredBy.ShouldBe("https://late4dtrain.com/kitchen");
    }

    public void ThenItShouldFailBecauseTheKitchenRejectedIt()
    {
        var exception = _failure.ShouldBeOfType<QueryFailedException>();

        exception.ErrorType.ShouldBe(QueryAnswers.RejectedErrorType);
        exception.ErrorMessage.ShouldBe("No message type is received here under the name \"com.late4dtrain.dinner.get.v1\".");
        StopApplications();
    }

    public void ThenItShouldTimeOut()
    {
        var exception = _failure.ShouldBeOfType<QueryTimeoutException>();

        exception.Timeout.ShouldBe(TimeSpan.FromMilliseconds(500));
        exception.DestinationName.ShouldBe(_queueName);
    }

    public void ThenTheQueryShouldHaveExpiredFromTheQueue()
    {
        StopApplications();

        uint messageCount = 1;
        var waited = Stopwatch.StartNew();
        while (messageCount > 0 && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(50);
            messageCount = _testChannel!.QueueDeclarePassiveAsync(_queueName).GetAwaiter().GetResult().MessageCount;
        }

        messageCount.ShouldBe(0u);
        CloseTestChannel();
    }

    public void ThenItShouldFailBecauseNoQueueReceivedIt()
    {
        _failure.ShouldBeAssignableTo<PublishException>().ShouldNotBeNull().IsReturn.ShouldBeTrue();
        StopApplications();
    }

    public void ThenEachShouldGetItsOwnDinner()
    {
        _failure.ShouldBeNull();
        _results.ShouldBe(_askedFor.Select(dinnerId => new DinnerView(dinnerId, "Risotto")));
        StopApplications();
    }

    public void ThenTheQueueShouldBeEmpty()
    {
        StopApplications();

        _testChannel!.BasicGetAsync(_queueName, autoAck: true).GetAwaiter().GetResult().ShouldBeNull();
        CloseTestChannel();
    }

    private void Ask(Guid dinnerId, bool kitchenClosed = false)
    {
        try
        {
            var router = _frontOfHouse!.GetRequiredService<IQueryRouter>();
            _results = new[] { router.QueryAsync<GetDinner, DinnerView?>(new GetDinner(dinnerId, kitchenClosed)).GetAwaiter().GetResult() };
        }
        catch (Exception exception)
        {
            _failure = exception;
        }
    }

    private void StartKitchen(Action<Route66RabbitMqOptions> configureRabbitMq)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_asked);
        services.AddTransient<IQueryHandler<GetDinner, DinnerView?>, GetDinnerHandler>();
        services.AddTransient<ICommandHandler<CookDinner>, CookDinnerHandler>();
        Start(services, configureRabbitMq, "https://late4dtrain.com/kitchen");
    }

    private ServiceProvider Start(IServiceCollection services, Action<Route66RabbitMqOptions> configureRabbitMq, string source = "https://late4dtrain.com/front-of-house")
    {
        services.AddRoute66(route66Options =>
        {
            route66Options.Source = new Uri(source);
            if (_restricted)
                route66Options.UseRabbitMq(new ConnectionFactory { Uri = new Uri(_connectionString) }, configureRabbitMq);
            else
                route66Options.UseRabbitMq(_connectionString, configureRabbitMq);
        });

        var serviceProvider = services.BuildServiceProvider();
        foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        _applications.Add(serviceProvider);
        return serviceProvider;
    }

    private void StopApplications()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        foreach (var serviceProvider in _applications)
        {
            foreach (var hostedService in serviceProvider.GetServices<IHostedService>())
            {
                hostedService.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }

            serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private void CloseTestChannel()
    {
        _testChannel!.CloseAsync().GetAwaiter().GetResult();
        _testConnection!.CloseAsync().GetAwaiter().GetResult();
    }

    [MessageType("com.late4dtrain.dinner.get.v1")]
    public sealed record GetDinner(Guid DinnerId, bool KitchenClosed) : IQuery<DinnerView?>;

    [MessageType("com.late4dtrain.dinner.cook.v1")]
    public sealed record CookDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerView(Guid DinnerId, string Dish);

    public sealed record AskedQuery(string MessageId, string CorrelationId, string? CausationId);

    public sealed class Asked
    {
        public ConcurrentQueue<AskedQuery> Queries { get; } = new();
    }

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, DinnerView?>
    {
        private readonly Asked _asked;

        public GetDinnerHandler(Asked asked)
        {
            _asked = asked;
        }

        public async Task<DinnerView?> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            _asked.Queries.Enqueue(new AskedQuery(context.MessageId, context.CorrelationId, context.CausationId));
            if (context.Query.KitchenClosed)
            {
                throw new InvalidOperationException("The kitchen is closed.");
            }

            // Long enough for concurrent queries to overlap.
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);

            return context.Query.DinnerId == Guid.Empty ? null : new DinnerView(context.Query.DinnerId, "Risotto");
        }
    }

    public sealed class CookDinnerHandler : ICommandHandler<CookDinner>
    {
        public Task HandleAsync(IMessageContext<CookDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
