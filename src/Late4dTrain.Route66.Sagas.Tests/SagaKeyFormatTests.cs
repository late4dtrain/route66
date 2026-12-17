using System.Globalization;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaKeyFormatTests
{
    internal static readonly DateTime First = new(2026, 12, 17, 8, 15, 45, 100, DateTimeKind.Utc);
    private static readonly DateTime Second = First.AddMilliseconds(555);

    public enum FormatSelection { Default, BeforeMapping, AfterMapping }

    [Theory]
    [InlineAutoData(FormatSelection.Default)]
    [InlineAutoData(FormatSelection.BeforeMapping)]
    [InlineAutoData(FormatSelection.AfterMapping)]
    public async Task APreciseKeyAppliesToAllMappingsRegardlessOfRegistrationOrder(FormatSelection selection, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAClockSaga(selection))
                .When(_ => scenario.WhenTwoStartsADuplicateAndTheirContinuationsArrive())
                .Then(_ => scenario.ThenEachWorkflowAdvancesTwice())
                .And(_ => scenario.AndTheNotificationsHaveIndependentIdentities())
                .BDDfy();
        }
    }

    [Theory]
    [InlineAutoData(FormatSelection.BeforeMapping)]
    [InlineAutoData(FormatSelection.AfterMapping)]
    public async Task AnExplicitOffsetFormatRejectsDateTimeOnEveryMapping(FormatSelection selection, Scenario scenario)
    {
        await using (scenario)
        {
            this.Given(_ => scenario.GivenAClockSaga(selection, SagaKeyFormat.DateTimeOffsetInstant))
                .When(_ => scenario.WhenBothMappingsReceiveUtcDates())
                .Then(_ => scenario.ThenBothDatesAreRejectedBeforeProcessing())
                .BDDfy();
        }
    }

    [Theory]
    [InlineData("en-GB", -7)]
    [InlineData("fr-FR", 0)]
    [InlineData("ar-EG", 9)]
    public void KeyFormatsAreInvariantAndInstantKeysIgnoreLocalOffsets(string culture, int offset)
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var instant = new DateTimeOffset(First).ToOffset(TimeSpan.FromHours(offset));
            var format = SagaKeyFormat.Default;
            format.Format("Order-ABC ").ShouldBe("Order-ABC ");
            format.Format(1234.56m).ShouldBe("1234.56");
            format.Format(Guid.Empty).ShouldBe(Guid.Empty.ToString("D"));
            format.Format(First).ShouldNotBe(format.Format(Second));
            format.Format(First.AddTicks(1)).ShouldBe("utc1:2026-12-17T08:15:45.1000001Z");
            format.Format(instant.AddTicks(1)).ShouldBe("instant1:2026-12-17T08:15:45.1000001Z");
            format.Format(instant).ShouldBe(SagaKeyFormat.DateTimeOffsetInstant.Format(new DateTimeOffset(First)));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified, FormatSelection.Default)]
    [InlineData(DateTimeKind.Local, FormatSelection.Default)]
    [InlineData(DateTimeKind.Unspecified, FormatSelection.BeforeMapping)]
    [InlineData(DateTimeKind.Local, FormatSelection.AfterMapping)]
    public async Task NonUtcDatesFailBeforeRunningAStep(DateTimeKind kind, FormatSelection selection)
    {
        await using var scenario = new Scenario();
        scenario.GivenAClockSaga(selection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Router.SendAsync(new Start(DateTime.SpecifyKind(First, kind))));
        scenario.Notices.ShouldBeEmpty();
    }

    [Fact]
    public void PreciseFormatsRejectOtherKeyDomainsAndRegistrationFreezes()
    {
        Assert.Throws<InvalidOperationException>(() => SagaKeyFormat.UtcDateTime.Format(new DateTimeOffset(First)));
        Assert.Throws<InvalidOperationException>(() => SagaKeyFormat.DateTimeOffsetInstant.Format(First));
        Assert.Throws<InvalidOperationException>(() => SagaKeyFormat.UtcDateTime.Format(First.ToString("O")));
        SagaRegistration<Clock, State>? registration = null;
        new ServiceCollection().AddRoute66(routes => routes.UseSagas(sagas =>
        {
            sagas.UseInMemoryStore();
            registration = sagas.Add<Clock, State>().StartsWith<Start>(message => message.Time);
            Assert.Throws<ArgumentNullException>(() => registration.UseKeyFormat(null!));
        }));
        Assert.Throws<InvalidOperationException>(() => registration!.UseKeyFormat(SagaKeyFormat.UtcDateTime));
    }

    public sealed record Start(DateTime Time) : ICommand;
    public sealed record Continue(DateTime Time) : ICommand;
    public sealed record Notice(string Key, int Count) : IEvent;
    public sealed class State
    {
        public int Steps { get; set; }
    }

    public sealed class Clock : IStartSagaHandler<State, Start>, IContinueSagaHandler<State, Continue>
    {
        public Task HandleAsync(ISagaContext<State, Start> context, CancellationToken token) =>
            context.PublishAsync(new Notice(context.SagaKey, ++context.State.Steps), token);
        public Task HandleAsync(ISagaContext<State, Continue> context, CancellationToken token) =>
            context.PublishAsync(new Notice(context.SagaKey, ++context.State.Steps), token);
    }

    public sealed class Scenario : IEventHandler<Notice>, IAsyncDisposable
    {
        private ServiceProvider _provider = null!;
        private Exception? _startFailure;
        private Exception? _continueFailure;
        internal ICommandRouter Router => _provider.GetRequiredService<ICommandRouter>();
        internal List<(Notice Notice, string Id)> Notices { get; } = new();

        public void GivenAClockSaga(FormatSelection selection) => GivenAClockSaga(selection, SagaKeyFormat.UtcDateTime);

        public void GivenAClockSaga(FormatSelection selection, SagaKeyFormat format)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEventHandler<Notice>>(this);
            services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Send<Start>();
                    direct.Send<Continue>();
                    direct.Publish<Notice>();
                });
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    var registration = sagas.Add<Clock, State>().Named("clock");
                    if (selection == FormatSelection.BeforeMapping)
                    {
                        registration.UseKeyFormat(format);
                    }
                    registration.StartsWith<Start>(start => start.Time).ContinuesWith<Continue>(step => step.Time);
                    if (selection == FormatSelection.AfterMapping)
                    {
                        registration.UseKeyFormat(format);
                    }
                });
            });
            _provider = services.BuildServiceProvider();
        }

        public async Task WhenBothMappingsReceiveUtcDates()
        {
            _startFailure = await Record.ExceptionAsync(() => Router.SendAsync(new Start(First)));
            _continueFailure = await Record.ExceptionAsync(() => Router.SendAsync(new Continue(First)));
        }

        public void ThenBothDatesAreRejectedBeforeProcessing()
        {
            _startFailure.ShouldBeOfType<InvalidOperationException>();
            _continueFailure.ShouldBeOfType<InvalidOperationException>();
            Notices.ShouldBeEmpty();
        }

        public async Task WhenTwoStartsADuplicateAndTheirContinuationsArrive()
        {
            foreach (var time in new[] { First, Second, First })
            {
                using var scope = MessageScope.BeginSendingAs(new MessageMetadata(time == First ? "start-1" : "start-2", "conversation", null));
                await Router.SendAsync(new Start(time));
            }
            await Router.SendAsync(new Continue(Second));
            await Router.SendAsync(new Continue(First));
        }

        public async Task ThenEachWorkflowAdvancesTwice()
        {
            var store = _provider.GetRequiredService<ISagaStateStore>();
            foreach (var time in new[] { First, Second })
            {
                var key = SagaKeyFormat.UtcDateTime.Format(time);
                var stored = (await store.FindAsync("clock", key)).ShouldNotBeNull();
                JsonSerializer.Deserialize<State>(stored.State!)!.Steps.ShouldBe(2);
                Notices.Where(n => n.Notice.Key == key).Select(n => n.Notice.Count).ShouldBe(new[] { 1, 2 });
            }
        }

        public void AndTheNotificationsHaveIndependentIdentities() => Notices.Select(n => n.Id).Distinct().Count().ShouldBe(4);

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken)
        {
            Notices.Add((context.Message, context.MessageId));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
