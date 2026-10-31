using System.Collections.Concurrent;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Late4dTrain.Route66.Direct.Tests.Fixtures;

public class DirectSchedulingFixture
{
    // Scheduled handlers run in the background after the clock moves, so checks wait for them, up to a limit.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    // How long a check waits to be sure a handler that shouldn't run doesn't.
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(200);

    private readonly FakeTimeProvider _clock = new();
    private readonly LogRecorder _logs = new();
    private readonly HandledMessages _handled = new();
    private readonly List<bool> _cancellationResults = new();
    private ServiceProvider? _serviceProvider;
    private Func<Task>? _scheduleAction;
    private ScheduledMessage? _scheduled;
    private DateTimeOffset _scheduledFrom;

    public void GivenScheduledHandlersAreRegisteredWithAControllableClock()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton(_handled);

        services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Receive<SendReminder>().WithHandler<SendReminderHandler>();
                directOptions.Receive<BurnDinner>().WithHandler<BurnDinnerHandler>();
                directOptions.Receive<DinnerIsReady>()
                    .WithHandler<DinnerIsReadyAuditHandler>()
                    .WithHandler<DinnerIsReadyProjectionHandler>();

                directOptions.ScheduleSend<SendReminder>();
                directOptions.ScheduleSend<BurnDinner>();
                directOptions.SchedulePublish<DinnerIsReady>();
            });
        });

        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenSchedulingSendReminderIn(TimeSpan delay)
    {
        _scheduledFrom = _clock.GetUtcNow();
        _scheduled = Router.ScheduleSendAsync(new SendReminder(Guid.NewGuid()), delay).GetAwaiter().GetResult();
    }

    public void WhenSendingSendReminderImmediately()
    {
        Router.SendAsync(new SendReminder(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenSchedulingSendReminderInAConversation(TimeSpan delay)
    {
        using (MessageScope.BeginConversation("conversation-from-request"))
        {
            WhenSchedulingSendReminderIn(delay);
        }
    }

    public void WhenSchedulingSendReminderForAMinuteAgo()
    {
        Router.ScheduleSendAsync(new SendReminder(Guid.NewGuid()), _clock.GetUtcNow().AddMinutes(-1)).GetAwaiter().GetResult();
    }

    public void WhenSchedulingDinnerIsReadyIn(TimeSpan delay)
    {
        _scheduled = Router.SchedulePublishAsync(new DinnerIsReady(Guid.NewGuid()), delay).GetAwaiter().GetResult();
    }

    public void WhenPublishingDinnerIsReadyImmediately()
    {
        Router.PublishAsync(new DinnerIsReady(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void WhenCancellingAReminderThatWasNeverScheduled()
    {
        _cancellationResults.Add(Router.CancelScheduledSendAsync<SendReminder>(Guid.NewGuid().ToString()).GetAwaiter().GetResult());
    }

    public void WhenCancellingAReminderWithoutAnId()
    {
        var router = Router;
        _scheduleAction = () => router.CancelScheduledSendAsync<SendReminder>(null!);
    }

    public void AndTheScheduledReminderIsCancelled()
    {
        _cancellationResults.Add(Router.CancelScheduledSendAsync<SendReminder>(_scheduled!.Id).GetAwaiter().GetResult());
    }

    public void AndTheScheduledReminderIsCancelledAsABurnDinnerCommand()
    {
        _cancellationResults.Add(Router.CancelScheduledSendAsync<BurnDinner>(_scheduled!.Id).GetAwaiter().GetResult());
    }

    public void AndTheScheduledDinnerIsReadyIsCancelled()
    {
        _cancellationResults.Add(Router.CancelScheduledPublishAsync<DinnerIsReady>(_scheduled!.Id).GetAwaiter().GetResult());
    }

    public void AndAnotherReminderIsScheduledIn(TimeSpan delay)
    {
        Router.ScheduleSendAsync(new SendReminder(Guid.NewGuid()), delay).GetAwaiter().GetResult();
    }

    public void AndTheReminderHasBeenHandled()
    {
        WaitUntil(() => Handled.Count >= 1);
    }

    public void WhenSchedulingAFailingCommandIn(TimeSpan delay)
    {
        Router.ScheduleSendAsync(new BurnDinner(Guid.NewGuid()), delay).GetAwaiter().GetResult();
    }

    public void WhenSchedulingSendReminderWithANegativeDelay()
    {
        var router = Router;
        _scheduleAction = () => router.ScheduleSendAsync(new SendReminder(Guid.NewGuid()), TimeSpan.FromSeconds(-1));
    }

    public void WhenSchedulingACommandThatIsNotRouted()
    {
        var router = Router;
        _scheduleAction = () => router.ScheduleSendAsync(new CancelDinner(Guid.NewGuid()), TimeSpan.FromMinutes(1));
    }

    // Pauses briefly afterwards, so a scheduler that waits in steps has set its next timer before the clock moves again.
    public void AndTheClockMovesOn(TimeSpan elapsed)
    {
        _clock.Advance(elapsed);
        Thread.Sleep(QuietPeriod);
    }

    public void AndTheApplicationShutsDown()
    {
        _serviceProvider!.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public void ThenTheScheduledMessageShouldBeDueIn(TimeSpan delay)
    {
        _scheduled.Should().NotBeNull();

        _scheduled!.Id.Should().NotBeNullOrEmpty();
        _scheduled.DeliverAt.Should().Be(_scheduledFrom + delay);
    }

    public void ThenTheCancellationsShouldHaveReturned(bool[] expectedResults)
    {
        _cancellationResults.Should().Equal(expectedResults);
    }

    public void ThenCancellingShouldFailBecauseTheIdIsMissing()
    {
        _scheduleAction.Should().NotBeNull();

        _scheduleAction!.Should().ThrowAsync<ArgumentNullException>()
            .GetAwaiter()
            .GetResult();
    }

    public void ThenNoHandlerShouldHaveRun()
    {
        Thread.Sleep(QuietPeriod);

        Handled.Should().BeEmpty();
    }

    public void ThenTheReminderShouldBeHandledOnceWithAMessageId()
    {
        WaitUntil(() => Handled.Count >= 1);
        Thread.Sleep(QuietPeriod);

        var handled = Handled.Should().ContainSingle().Subject;
        handled.HandlerName.Should().Be(nameof(SendReminderHandler));
        handled.MessageId.Should().NotBeNullOrEmpty();
    }

    public void ThenTheReminderShouldBeHandledTwice()
    {
        WaitUntil(() => Handled.Count >= 2);
        Thread.Sleep(QuietPeriod);

        Handled.Should().HaveCount(2);
        Handled.Should().OnlyContain(handled => handled.HandlerName == nameof(SendReminderHandler));
    }

    public void ThenTheReminderShouldBeHandledInTheConversationItWasScheduledFrom()
    {
        WaitUntil(() => Handled.Count >= 1);

        Handled.Should().ContainSingle().Which.CorrelationId.Should().Be("conversation-from-request");
    }

    public void ThenBothEventHandlersShouldHaveRun()
    {
        WaitUntil(() => Handled.Count >= 2);

        Handled.Select(handled => handled.HandlerName).Should()
            .BeEquivalentTo(nameof(DinnerIsReadyAuditHandler), nameof(DinnerIsReadyProjectionHandler));
    }

    public void ThenBothEventHandlersShouldHaveRunTwice()
    {
        WaitUntil(() => Handled.Count >= 4);
        Thread.Sleep(QuietPeriod);

        Handled.Select(handled => handled.HandlerName).Should().BeEquivalentTo(
            nameof(DinnerIsReadyAuditHandler), nameof(DinnerIsReadyAuditHandler),
            nameof(DinnerIsReadyProjectionHandler), nameof(DinnerIsReadyProjectionHandler));
    }

    public void ThenTheFailureShouldBeLogged()
    {
        WaitUntil(() => _logs.Entries.Any(entry => entry.Level == LogLevel.Error));

        var entry = _logs.Entries.Should().ContainSingle(logEntry => logEntry.Level == LogLevel.Error).Subject;
        entry.Message.Should().Contain(typeof(BurnDinner).FullName);
        entry.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("The dinner burnt.");
    }

    public void ThenTheDroppedMessageShouldBeLogged()
    {
        _logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Be("Dropped 1 scheduled direct messages that were still waiting at shutdown.");
    }

    public void ThenSchedulingShouldFailBecauseTheDelayIsNegative()
    {
        _scheduleAction.Should().NotBeNull();

        _scheduleAction!.Should().ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("A delay can't be negative.*")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenSchedulingShouldFailWithRouteNotFound()
    {
        _scheduleAction.Should().NotBeNull();

        _scheduleAction!.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for command type*")
            .GetAwaiter()
            .GetResult();
    }

    private IRoute66Router Router => _serviceProvider!.GetRequiredService<IRoute66Router>();

    private IReadOnlyCollection<HandledMessage> Handled => _handled.Messages;

    private static void WaitUntil(Func<bool> condition)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < WaitLimit)
        {
            Thread.Sleep(10);
        }
    }

    public sealed record SendReminder(Guid DinnerId) : ICommand;

    public sealed record BurnDinner(Guid DinnerId) : ICommand;

    public sealed record CancelDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record HandledMessage(string HandlerName, string MessageId, string CorrelationId);

    public sealed class HandledMessages
    {
        private readonly ConcurrentQueue<HandledMessage> _messages = new();

        public IReadOnlyCollection<HandledMessage> Messages => _messages;

        public void Record(string handlerName, IMessageContext<object> context)
        {
            _messages.Enqueue(new HandledMessage(handlerName, context.MessageId, context.CorrelationId));
        }
    }

    public sealed class SendReminderHandler : ICommandHandler<SendReminder>
    {
        private readonly HandledMessages _handled;

        public SendReminderHandler(HandledMessages handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<SendReminder> context, CancellationToken cancellationToken = default)
        {
            _handled.Record(nameof(SendReminderHandler), context);
            return Task.CompletedTask;
        }
    }

    public sealed class BurnDinnerHandler : ICommandHandler<BurnDinner>
    {
        public Task HandleAsync(IMessageContext<BurnDinner> context, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The dinner burnt.");
        }
    }

    public sealed class DinnerIsReadyAuditHandler : IEventHandler<DinnerIsReady>
    {
        private readonly HandledMessages _handled;

        public DinnerIsReadyAuditHandler(HandledMessages handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handled.Record(nameof(DinnerIsReadyAuditHandler), context);
            return Task.CompletedTask;
        }
    }

    public sealed class DinnerIsReadyProjectionHandler : IEventHandler<DinnerIsReady>
    {
        private readonly HandledMessages _handled;

        public DinnerIsReadyProjectionHandler(HandledMessages handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            _handled.Record(nameof(DinnerIsReadyProjectionHandler), context);
            return Task.CompletedTask;
        }
    }

    public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    public sealed class LogRecorder : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyCollection<LogEntry> Entries => _entries;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        public void Dispose()
        {
        }
    }
}
