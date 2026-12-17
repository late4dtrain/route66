using System.Diagnostics.Metrics;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Sagas;
using Late4dTrain.Route66.Serialization.SystemTextJson;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class RequiredEventHandlerTests
{
    [Theory]
    [InlineAutoData(Failure.Missing)]
    [InlineAutoData(Failure.Null)]
    [InlineAutoData(Failure.Activation)]
    [InlineAutoData(Failure.Cancelled)]
    [InlineAutoData(Failure.Lookup)]
    public async Task AFailedResolutionCannotInvokeAnEarlierSubscriberOrRememberTheEvent(Failure failure, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAStrictReceiver(failure))
            .When(_ => fixture.WhenProcessingAsync())
            .Then(_ => fixture.ThenTheFailureEscapesWithoutRetry(failure))
            .And(_ => fixture.AndNothingWasHandledOrRemembered())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task ACommittedReceiptStillRecoversWhenTheRequiredFactoryBreaks(bool replay, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnEnrolledHandler(!replay))
            .When(_ => fixture.WhenTheFactoryBreaksAfterCommitAsync(replay))
            .Then(_ => fixture.ThenEachFreshDeliveryRanOnceAndTheDuplicateRecovered())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task OptionalEventsCountOnlyReadableFreshDeliveries(Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnOptionalReceiver())
            .When(_ => fixture.WhenReceivingValidDuplicateAndMalformedEventsAsync())
            .Then(_ => fixture.ThenOneUnhandledEventWasRecorded())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task ARequiredRouteAcceptsASagaAdapterOrDecoratedHandlerWithoutActivatingItAtStartup(bool saga, Guid id)
    {
        await using var fixture = new Scenario(id);
        this.Given(_ => fixture.GivenAnAdapterOrDecorator(saga))
            .When(_ => fixture.WhenValidatingAndDeliveringAsync())
            .Then(_ => fixture.ThenExactlyOneHandlerRanAfterPreflight(saga))
            .BDDfy();
    }

    [Theory]
    [InlineData(typeof(GenericNotice<>))]
    [InlineData(typeof(NoticeCommand))]
    public void OnlyClosedEventContractsCanBeRequired(Type type)
    {
        Assert.Throws<InvalidOperationException>(() => ReceivableMessages.EnsureEvent(type));
    }

    public enum Failure { Missing, Null, Activation, Cancelled, Lookup }
    private sealed record Notice : IEvent;
    private sealed record GenericNotice<T> : IEvent;
    private sealed record NoticeCommand : ICommand;

    private sealed class NoticeState { }

    private sealed class NoticeSaga(Action handled) : IStartSagaHandler<NoticeState, Notice>
    {
        public Task HandleAsync(ISagaContext<NoticeState, Notice> context, CancellationToken cancellationToken)
        {
            handled();
            return Task.CompletedTask;
        }
    }

    private sealed class Decorator(Observer inner) : IEventHandler<Notice>
    {
        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken) =>
            inner.HandleAsync(context, cancellationToken);
    }

    private sealed class UnavailableStore : IHandlerExecutionPolicy
    {
        public ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token)
        {
            purpose.ShouldBe(ProbePurpose.PreviousOwnership);
            throw new IOException("Store unavailable");
        }

        public Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage =>
            throw new InvalidOperationException("Must never reserve fresh work.");
    }

    private sealed class Observer(Action handled, Action disposed) : IEventHandler<Notice>, IDisposable
    {
        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken cancellationToken = default)
        {
            handled();
            return Task.CompletedTask;
        }

        public void Dispose() => disposed();
    }

    private sealed class Scenario(Guid id) : IAsyncDisposable, IHandledMessageStore, IDuplicateRecovery<Notice>
    {
        private readonly ServiceCollection _services = new();
        private readonly MeterListener _listener = new();
        private readonly Route66Metrics _receiverMetrics = new();
        private readonly HashSet<string> _remembered = new();
        private ServiceProvider _provider = null!;
        private ReceivedMessageProcessor _receiver = null!;
        private Exception? _error;
        private int _activations;
        private int _callbacks;
        private int _disposals;
        private int _recoveries;
        private bool _broken;
        private long _unhandled;

        private MessageEnvelope Envelope(string messageId, bool valid = true) =>
            new(messageId, "urn:test", "notice", DateTimeOffset.UtcNow, "application/json", "conversation", null,
                valid ? "{}"u8.ToArray() : "{"u8.ToArray());

        public void GivenAStrictReceiver(Failure failure)
        {
            _services.AddRoute66(routes =>
            {
                routes.UseRecoverability();
                if (failure == Failure.Lookup)
                {
                    _services.AddSingleton<IDuplicateRecovery<Notice>>(this);
                    routes.AddExecutionPolicy<UnavailableStore>(new[] { typeof(Notice) });
                }
            });
            if (failure != Failure.Missing)
            {
                _services.AddScoped<IEventHandler<Notice>>(_ => new Observer(() => _callbacks++, () => _disposals++));
                _services.AddTransient<IEventHandler<Notice>>(_ =>
                {
                    _activations++;
                    return failure switch
                    {
                        Failure.Activation => throw new FormatException(),
                        Failure.Cancelled => throw new OperationCanceledException(),
                        _ => null!
                    };
                });
            }
            Build(required: true);
        }

        public void GivenAnEnrolledHandler(bool required)
        {
            _services.AddTransient<IEventHandler<Notice>>(_ => _broken ? null! : new Observer(() => _callbacks++, () => _disposals++));
            _services.AddSingleton<IDuplicateRecovery<Notice>>(this);
            _services.AddRoute66(routes => routes.UseInbox(options => options.UseInMemoryStore()));
            Build(required);
        }

        public void GivenAnAdapterOrDecorator(bool saga)
        {
            if (saga)
            {
                _services.AddRoute66(routes => routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<NoticeSaga, NoticeState>().StartsWith<Notice>(_ => id);
                }));
                _services.AddTransient(_ =>
                {
                    _activations++;
                    return new NoticeSaga(() => _callbacks++);
                });
            }
            else
            {
                _services.AddRoute66(_ => { });
                _services.AddScoped(_ => new Observer(() => _callbacks++, () => _disposals++));
                _services.AddScoped<IEventHandler<Notice>>(provider =>
                {
                    _activations++;
                    return new Decorator(provider.GetRequiredService<Observer>());
                });
            }
            Build(required: true);
        }

        public async Task WhenValidatingAndDeliveringAsync()
        {
            _receiver.ValidateHandlers("notices");
            _activations.ShouldBe(0);
            (await _receiver.ProcessAsync(Envelope(id.ToString()))).IsHandled.ShouldBeTrue();
        }

        public void ThenExactlyOneHandlerRanAfterPreflight(bool saga)
        {
            _activations.ShouldBe(1);
            _callbacks.ShouldBe(1);
            _disposals.ShouldBe(saga ? 0 : 1);
        }

        public void GivenAnOptionalReceiver()
        {
            _services.AddRoute66(_ => { });
            Build(required: false);
            var meter = _receiverMetrics.Meter;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == meter && instrument.Name == "route66.unhandled_events")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
            {
                tags.Length.ShouldBe(1);
                tags[0].Key.ShouldBe("route66.message.type");
                tags[0].Value.ShouldBe(typeof(Notice).FullName);
                _unhandled += count;
            });
            _listener.Start();
        }

        private void Build(bool required)
        {
            _provider = _services.BuildServiceProvider();
            var requirements = new List<Type>();
            if (required)
            {
                requirements.Add(typeof(Notice));
            }
            var contracts = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase) { ["NOTICE"] = typeof(Notice) };
            _receiver = new ReceivedMessageProcessor(contracts,
                new SystemTextJsonMessageSerializer(), _provider.GetRequiredService<HandlerRunner>(),
                this, null, _receiverMetrics, null, requirements);
            requirements.Clear();
            if (required)
            {
                // Changes to the caller's map must not bypass the receiver's strict policy.
                contracts["notice"] = typeof(GenericNotice<int>);
            }
        }

        public async Task WhenProcessingAsync() =>
            _error = await Record.ExceptionAsync(() => _receiver.ProcessAsync(Envelope(id.ToString())));

        public void ThenTheFailureEscapesWithoutRetry(Failure failure)
        {
            if (failure == Failure.Cancelled)
            {
                _error.ShouldBeOfType<OperationCanceledException>();
            }
            else
            {
                var error = _error.ShouldBeOfType<RequiredHandlerUnavailableException>();
                error.Contract.ShouldBe(typeof(Notice));
                if (failure == Failure.Activation)
                {
                    error.InnerException.ShouldBeOfType<FormatException>();
                }
                if (failure == Failure.Lookup)
                {
                    error.InnerException.ShouldBeOfType<IOException>();
                }
            }
            _activations.ShouldBe(failure == Failure.Missing ? 0 : 1);
            _disposals.ShouldBe(_activations);
        }

        public void AndNothingWasHandledOrRemembered()
        {
            _callbacks.ShouldBe(0);
            _remembered.ShouldBeEmpty();
        }

        public async Task WhenTheFactoryBreaksAfterCommitAsync(bool replay)
        {
            Task<ReceiveResult> Deliver(MessageEnvelope message) =>
                replay ? _receiver.ReplayAsync(message) : _receiver.ProcessAsync(message);

            (await _receiver.ProcessAsync(Envelope(id.ToString()))).IsHandled.ShouldBeTrue();
            _broken = true;
            (await Deliver(Envelope(id.ToString(), valid: false))).IsHandled.ShouldBeTrue();
            await Should.ThrowAsync<RequiredHandlerUnavailableException>(() => Deliver(Envelope("fresh")));
            _broken = false;
            (await _receiver.ProcessAsync(Envelope("fresh"))).IsHandled.ShouldBeTrue();
        }

        public void ThenEachFreshDeliveryRanOnceAndTheDuplicateRecovered()
        {
            _callbacks.ShouldBe(2);
            _disposals.ShouldBe(2);
            _recoveries.ShouldBe(1);
            _remembered.ShouldBeEmpty();
        }

        public async Task WhenReceivingValidDuplicateAndMalformedEventsAsync()
        {
            (await _receiver.ProcessAsync(Envelope(id.ToString()))).IsHandled.ShouldBeTrue();
            (await _receiver.ProcessAsync(Envelope(id.ToString()))).IsHandled.ShouldBeTrue();
            (await _receiver.ProcessAsync(Envelope("other", valid: false))).IsHandled.ShouldBeFalse();
        }

        public void ThenOneUnhandledEventWasRecorded()
        {
            _unhandled.ShouldBe(1);
            _remembered.Count.ShouldBe(1);
        }

        public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token)
        {
            _recoveries++;
            return Task.CompletedTask;
        }

        public Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_remembered.Contains(messageId));

        public Task RememberAsync(string messageId, CancellationToken cancellationToken = default)
        {
            _remembered.Add(messageId);
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            _receiverMetrics.Meter.Dispose();
            if (_provider is not null)
            {
                await _provider.DisposeAsync();
            }
        }
    }
}
