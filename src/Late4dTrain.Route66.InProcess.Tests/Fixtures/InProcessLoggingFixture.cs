using System.Collections.Concurrent;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessLoggingFixture
{
    private const string Conversation = "dinner-for-two";

    // In the message only: nothing Route66 logs may contain it.
    private const string GuestAllergy = "allergic-to-peanuts-4711";

    private readonly ConcurrentQueue<string> _handledMessageIds = new();
    private ServiceProvider? _serviceProvider;
    private string? _scheduledMessageId;

    public void GivenAnApplicationWhoseHandlersLog()
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddFakeLogging());
        services.AddSingleton(_handledMessageIds);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddRoute66(route66Options => route66Options.UseInProcess(inProcessOptions =>
        {
            inProcessOptions.RegisterHandlersFor<MakeDinner>();
            inProcessOptions.RegisterHandlersFor<DinnerIsReady>();
        }));

        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenMakeDinnerIsSentInAConversation()
    {
        using (MessageScope.BeginConversation(Conversation))
        {
            Router.SendAsync(new MakeDinner(Guid.NewGuid(), GuestAllergy)).GetAwaiter().GetResult();
        }
    }

    public void WhenMakeDinnerIsScheduledAndCancelled()
    {
        var scheduled = Router.ScheduleSendAsync(new MakeDinner(Guid.NewGuid(), GuestAllergy), TimeSpan.FromHours(1)).GetAwaiter().GetResult();
        _scheduledMessageId = scheduled.Id;
        Router.CancelScheduledSendAsync<MakeDinner>(scheduled.Id).GetAwaiter().GetResult();
    }

    public void ThenTheCommandHandlersLogShouldCarryTheCommandsIdsAsAScope()
    {
        var commandId = _handledMessageIds.First();

        MessageScopesOf(HandlerLog("Making dinner.")).Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["MessageType"] = typeof(MakeDinner).FullName,
            ["MessageId"] = commandId,
            ["CorrelationId"] = Conversation,
            ["CausationId"] = null
        });
    }

    // Published in-process from the command's handler, the event is handled inside the command's handling, so its scope
    // is the innermost of the two.
    public void ThenTheEventHandlersLogShouldCarryTheEventsIdsInsideTheCommandsScope()
    {
        var commandId = _handledMessageIds.First();
        var eventId = _handledMessageIds.Last();

        var scopes = MessageScopesOf(HandlerLog("Serving dinner."));
        scopes.Should().HaveCount(2);
        scopes[0]["MessageId"].Should().Be(commandId);
        scopes[1].Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["MessageType"] = typeof(DinnerIsReady).FullName,
            ["MessageId"] = eventId,
            ["CorrelationId"] = Conversation,
            ["CausationId"] = commandId
        });
    }

    public void ThenRoute66ShouldLogHandlingAndHandledAtDebugForEachMessage()
    {
        var runnerLogs = Logs.Where(record => record.Category == "Late4dTrain.Route66.Handling.HandlerRunner").ToList();

        runnerLogs.Select(record => (record.Id.Id, record.Id.Name, record.Level, MessageType: record.GetStructuredStateValue("MessageType")))
            .Should().Equal(
                (1001, "HandlingMessage", LogLevel.Debug, typeof(MakeDinner).FullName),
                (1001, "HandlingMessage", LogLevel.Debug, typeof(DinnerIsReady).FullName),
                (1002, "MessageHandled", LogLevel.Debug, typeof(DinnerIsReady).FullName),
                (1002, "MessageHandled", LogLevel.Debug, typeof(MakeDinner).FullName));
        runnerLogs.Select(record => record.GetStructuredStateValue("MessageId"))
            .Should().Equal(_handledMessageIds.First(), _handledMessageIds.Last(), _handledMessageIds.Last(), _handledMessageIds.First());
    }

    public void ThenTheSchedulerShouldLogTheScheduleAndTheCancellation()
    {
        Logs.Where(record => record.Category == "Late4dTrain.Route66.InProcess.InProcessScheduler")
            .Select(record => (record.Id.Id, record.Id.Name, record.Level, Id: record.GetStructuredStateValue("ScheduledMessageId")))
            .Should().Equal(
                (2001, "MessageScheduled", LogLevel.Debug, _scheduledMessageId),
                (2002, "ScheduledMessageCancelled", LogLevel.Debug, _scheduledMessageId));
    }

    public void ThenNoLogShouldContainTheMessagesContent()
    {
        foreach (var record in Logs)
        {
            record.Message.Should().NotContain(GuestAllergy);
            record.StructuredState?.Select(property => property.Value).Should().NotContain(value => value != null && value.Contains(GuestAllergy));
            record.Scopes.Select(scope => scope?.ToString()).Should().NotContain(scope => scope != null && scope.Contains(GuestAllergy));
        }
    }

    private IRoute66Router Router => _serviceProvider!.GetRequiredService<IRoute66Router>();

    private IReadOnlyList<FakeLogRecord> Logs => _serviceProvider!.GetFakeLogCollector().GetSnapshot();

    private FakeLogRecord HandlerLog(string message)
    {
        return Logs.Should().ContainSingle(record => record.Message == message).Subject;
    }

    // The scopes Route66 began around messages' handlers, outermost first, as properties.
    private static List<Dictionary<string, object?>> MessageScopesOf(FakeLogRecord record)
    {
        return record.Scopes.OfType<IReadOnlyList<KeyValuePair<string, object?>>>()
            .Select(scope => scope.ToDictionary(property => property.Key, property => property.Value))
            .ToList();
    }

    public sealed record MakeDinner(Guid DinnerId, string GuestAllergy) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ConcurrentQueue<string> _handledMessageIds;
        private readonly ILogger<MakeDinnerHandler> _logger;

        public MakeDinnerHandler(ConcurrentQueue<string> handledMessageIds, ILogger<MakeDinnerHandler> logger)
        {
            _handledMessageIds = handledMessageIds;
            _logger = logger;
        }

        public async Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _handledMessageIds.Enqueue(context.MessageId);
            _logger.LogInformation("Making dinner.");
            await context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        private readonly ConcurrentQueue<string> _handledMessageIds;
        private readonly ILogger<DinnerIsReadyHandler> _logger;

        public DinnerIsReadyHandler(ConcurrentQueue<string> handledMessageIds, ILogger<DinnerIsReadyHandler> logger)
        {
            _handledMessageIds = handledMessageIds;
            _logger = logger;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handledMessageIds.Enqueue(context.MessageId);
            _logger.LogInformation("Serving dinner.");
            return Task.CompletedTask;
        }
    }
}
