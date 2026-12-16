using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Testing;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class RecoverabilityPolicyFixture
{
    private readonly Clock _clock = new();
    private readonly List<TimeSpan> _delays = new();
    private readonly List<double> _initialSamples = new();
    private readonly List<double> _cappedSamples = new();
    private readonly RecoverabilityOptions _options = new();
    private RecoverabilityPolicy _immediate = null!;
    private RecoverabilityPolicy _policy = null!;
    private Handler _handler = null!;
    private ServiceCollection _services = null!;
    private Exception? _failure;
    private bool _completedDuringBackoff;
    private CollectedMeasurement<long>[] _metrics = null!;
    private int[] _logIds = null!;

    public void GivenAnExtremeMultiplierWithZeroAndPositiveDelays()
    {
        _options.InitialDelay = TimeSpan.Zero;
        _options.BackoffMultiplier = double.MaxValue;
        _immediate = new RecoverabilityPolicy(_options);
        _options.InitialDelay = TimeSpan.FromMilliseconds(1);
        _options.JitterRatio = 0;
        _policy = new RecoverabilityPolicy(_options);
    }

    public void WhenCalculatingBoundaryDelays()
    {
        _delays.Add(_immediate.DelayFor(int.MaxValue));
        _delays.Add(_policy.DelayFor(1));
        _delays.Add(_policy.DelayFor(2));
        _delays.Add(_policy.DelayFor(int.MaxValue));
    }

    public void ThenZeroRemainsImmediate() => _delays[0].ShouldBe(TimeSpan.Zero);

    public void AndThePositiveDelayStopsAtTheCap() =>
        _delays.Skip(1).ShouldBe(new[] { _options.InitialDelay, _options.MaxDelay, _options.MaxDelay });

    public void GivenFiftyPercentJitterWithATwoSecondCap()
    {
        _policy = new RecoverabilityPolicy(new RecoverabilityOptions
        {
            InitialDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(2),
            JitterRatio = 0.5
        });
    }

    public void WhenSamplingInitialAndCappedDelays()
    {
        for (var i = 0; i < 100; i++)
        {
            _initialSamples.Add(_policy.DelayFor(1).TotalMilliseconds);
            _cappedSamples.Add(_policy.DelayFor(20).TotalMilliseconds);
        }
    }

    public void ThenTheInitialSamplesStayWithinTheJitterRange() =>
        _initialSamples.ShouldAllBe(ms => ms >= 500 && ms <= 1500);

    public void AndTheCappedSamplesNeverExceedTheMaximum() =>
        _cappedSamples.ShouldAllBe(ms => ms >= 1000 && ms <= 2000);

    public void GivenAnInfiniteJitterOverride() => _options.JitterRatio = double.PositiveInfinity;

    public void WhenRegisteringTheWorkPolicy() =>
        _failure = Record.Exception(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRecoverability<Work>(options => options.JitterRatio = _options.JitterRatio)));

    public void ThenRegistrationRejectsTheJitterRatio() =>
        _failure.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe("JitterRatio");

    private void FailFirst(int count)
    {
        _handler = new Handler { Failures = count };
        _services = Services(_handler, _clock);
    }

    public void GivenFourFailuresAndAnOverriddenRetryLimit()
    {
        FailFirst(4);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Recoverability:InitialDelay"] = "00:00:00.010",
            ["Recoverability:MaxDelay"] = "00:00:00.070",
            ["Recoverability:BackoffMultiplier"] = "3",
            ["Recoverability:JitterRatio"] = "0",
            ["Recoverability:MaxRetries"] = "1"
        }).Build();
        _services.AddRoute66(config, routes => routes.UseRecoverability(options => options.MaxRetries = 4));
    }

    public void GivenAHandlerThatKeepsFailing()
    {
        FailFirst(5);
        _services.AddRoute66(routes => routes.UseRecoverability());
    }

    public void GivenEachDispatchHasOneRetry()
    {
        FailFirst(2);
        _services.AddRoute66(routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 1;
            options.JitterRatio = 0;
        }));
    }

    public void GivenAClassifierThatThrows()
    {
        FailFirst(3);
        _services.AddRoute66(routes => routes.UseRecoverability(options =>
            options.ShouldRetry = _ => throw new InvalidOperationException("classifier")));
    }

    private static MetricCollector<long> CollectRetries(IServiceProvider provider) =>
        new(provider.GetRequiredService<IMeterFactory>(), Route66Telemetry.MeterName, "route66.handler.retries");

    private static int[] LogIds(IServiceProvider provider) =>
        provider.GetRequiredService<FakeLogger<HandlerRunner>>().Collector.GetSnapshot().Select(log => log.Id.Id).ToArray();

    public async Task WhenAdvancingTheClockThroughFourRetries()
    {
        await using var provider = _services.BuildServiceProvider();
        using var retries = CollectRetries(provider);
        var task = Dispatch(provider);
        for (var i = 0; i < 4; i++)
        {
            var delay = await _clock.NextAsync();
            _delays.Add(delay.Duration);
            _completedDuringBackoff |= task.IsCompleted;
            delay.Elapse();
        }

        await task.WaitAsync(TimeSpan.FromSeconds(5));
        _metrics = retries.GetMeasurementSnapshot().ToArray();
    }

    public async Task WhenCancellingDuringTheFirstBackoff()
    {
        await using var provider = _services.BuildServiceProvider();
        using var retries = CollectRetries(provider);
        using var stop = new CancellationTokenSource();
        var task = Dispatch(provider, stop.Token);
        _delays.Add((await _clock.NextAsync()).Duration);
        stop.Cancel();
        _failure = await Record.ExceptionAsync(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        _metrics = retries.GetMeasurementSnapshot().ToArray();
        _logIds = LogIds(provider);
    }

    public async Task WhenTwoDispatchesRetryInReverseOrder()
    {
        await using var provider = _services.BuildServiceProvider();
        var first = Dispatch(provider);
        var second = Dispatch(provider);
        var wait1 = await _clock.NextAsync();
        var wait2 = await _clock.NextAsync();
        _delays.Add(wait1.Duration);
        _delays.Add(wait2.Duration);
        wait2.Elapse();
        wait1.Elapse();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
    }

    public async Task WhenDispatchingFailingWork()
    {
        await using var provider = _services.BuildServiceProvider();
        _failure = await Record.ExceptionAsync(() => Dispatch(provider).WaitAsync(TimeSpan.FromSeconds(5)));
        _logIds = LogIds(provider);
    }

    public void ThenDispatchWaitedForTheConfiguredCappedDelays()
    {
        _delays.Select(delay => delay.TotalMilliseconds).ShouldBe(new[] { 10d, 30d, 70d, 70d });
        _completedDuringBackoff.ShouldBeFalse();
    }

    public void AndTheHandlerWasCalled(int count) => _handler.Calls.ShouldBe(count);

    public void AndEachRetryReportedTheContractAndFailure()
    {
        _metrics.Length.ShouldBe(4);
        foreach (var measurement in _metrics)
        {
            measurement.Value.ShouldBe(1);
            measurement.Tags["route66.message.type"].ShouldBe(typeof(Work).FullName);
            measurement.Tags["error.type"].ShouldBe(typeof(IOException).FullName);
        }
    }

    public void ThenTheDispatchWasCancelledDuringTheDefaultDelay()
    {
        _delays.ShouldHaveSingleItem().TotalMilliseconds.ShouldBeInRange(80d, 120d);
        _failure.ShouldBeAssignableTo<OperationCanceledException>();
    }

    public void AndOneScheduledRetryWasLoggedWithoutAnAttempt()
    {
        _logIds.Count(id => id == 1010).ShouldBe(1);
        _metrics.ShouldBeEmpty();
    }

    public void ThenEachDispatchWaitedForItsOwnFirstDelay() =>
        _delays.Select(delay => delay.TotalMilliseconds).ShouldBe(new[] { 100d, 100d });

    public void ThenTheOriginalHandlerErrorEscapes() =>
        _failure.ShouldBeOfType<IOException>().Message.ShouldBe("Temporary failure.");

    public void AndBothRecoveryFailuresWereLogged()
    {
        _logIds.Count(id => id == 1012).ShouldBe(1);
        _logIds.Count(id => id == 1011).ShouldBe(1);
    }

    private static ServiceCollection Services(Handler handler, Clock clock)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ICommandHandler<Work>>(handler);
        var logger = new FakeLogger<HandlerRunner>();
        services.AddSingleton(logger);
        services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(new LoggerFactory(logger));
        return services;
    }

    internal static Task Dispatch(IServiceProvider provider, CancellationToken token = default)
        => provider.GetRequiredService<HandlerRunner>().RunCommandHandlerAsync(new Work(), MessageMetadata.ForNewMessage(), token);

    public sealed record Work : ICommand;

    internal sealed class Handler : ICommandHandler<Work>
    {
        public int Calls;
        public int Failures { get; init; }

        public Task HandleAsync(IMessageContext<Work> context, CancellationToken token)
        {
            if (Interlocked.Increment(ref Calls) <= Failures)
            {
                throw new IOException("Temporary failure.");
            }

            return Task.CompletedTask;
        }
    }

    internal sealed class FaultyScope(Handler handler, bool reject) : ICommandHandler<Work>, IAsyncDisposable
    {
        public Task HandleAsync(IMessageContext<Work> context, CancellationToken token)
        {
            handler.Calls++;
            return reject ? throw new DeadLetterMessageException("rejected") : Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => throw new IOException("cleanup");
    }

    private sealed class LoggerFactory(FakeLogger<HandlerRunner> logger) : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => logger;
        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class Clock : TimeProvider
    {
        private readonly Channel<(TimeSpan Duration, Action Elapse)> _delays = Channel.CreateUnbounded<(TimeSpan, Action)>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _delays.Writer.TryWrite((dueTime, () => callback(state)));
            return timer;
        }

        public Task<(TimeSpan Duration, Action Elapse)> NextAsync()
            => _delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }
}
