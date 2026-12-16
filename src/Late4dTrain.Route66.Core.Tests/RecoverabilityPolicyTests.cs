using System.Diagnostics.Metrics;
using System.Threading.Channels;
using FluentAssertions;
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

namespace Late4dTrain.Route66.Core.Tests;

public class RecoverabilityPolicyTests
{
    [Theory]
    [InlineData(1, 0, 80)]
    [InlineData(1, 0.5, 100)]
    [InlineData(1, 1, 120)]
    [InlineData(2, 0.5, 200)]
    [InlineData(3, 0.5, 400)]
    [InlineData(4, 0.5, 800)]
    [InlineData(5, 0.5, 1600)]
    [InlineData(8, 0.5, 10000)]
    [InlineData(int.MaxValue, 0, 8000)]
    [InlineData(int.MaxValue, 1, 10000)]
    public void DefaultBackoffVariesAroundTheCappedExponentialDelay(int retry, double sample, int milliseconds)
    {
        var policy = new RecoverabilityPolicy(new RecoverabilityOptions());
        Assert.Equal(3, policy.MaxRetries);
        Assert.Equal(RetryExhaustionAction.DeadLetter, policy.OnExhaustion);
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), policy.DelayFor(retry, sample));
    }

    [Fact]
    public void ZeroDelayAndHugeMultipliersCannotOverflow()
    {
        var options = new RecoverabilityOptions { InitialDelay = TimeSpan.Zero, BackoffMultiplier = double.MaxValue };
        var immediate = new RecoverabilityPolicy(options);
        options.InitialDelay = TimeSpan.FromMilliseconds(1);
        options.JitterRatio = 0;
        var capped = new RecoverabilityPolicy(options);

        Assert.Equal(TimeSpan.Zero, immediate.DelayFor(int.MaxValue));
        Assert.Equal(options.InitialDelay, capped.DelayFor(1));
        Assert.Equal(options.MaxDelay, capped.DelayFor(2));
        Assert.Equal(options.MaxDelay, capped.DelayFor(int.MaxValue));
    }

    [Fact]
    public void JitterStaysWithinBoundsEvenAtTheMaximum()
    {
        var policy = new RecoverabilityPolicy(new RecoverabilityOptions
        {
            InitialDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(2),
            JitterRatio = 0.5
        });

        for (var i = 0; i < 100; i++)
        {
            Assert.InRange(policy.DelayFor(1).TotalMilliseconds, 500, 1500);
            Assert.InRange(policy.DelayFor(20).TotalMilliseconds, 1000, 2000);
        }
    }

    [Theory]
    [InlineData("MaxRetries", "-1")]
    [InlineData("InitialDelay", "-00:00:00.001")]
    [InlineData("MaxDelay", "00:00:00.050")]
    [InlineData("MaxDelay", "50.00:00:00")]
    [InlineData("BackoffMultiplier", "0.5")]
    [InlineData("BackoffMultiplier", "NaN")]
    [InlineData("BackoffMultiplier", "Infinity")]
    [InlineData("JitterRatio", "-0.01")]
    [InlineData("JitterRatio", "1.01")]
    [InlineData("JitterRatio", "NaN")]
    [InlineData("OnExhaustion", "42")]
    public void InvalidConfigurationFailsAtRegistration(string setting, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Recoverability:{setting}"] = value
        }).Build();

        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddRoute66(config));
        Assert.Equal(setting, error.ParamName);
    }

    [Fact]
    public void InvalidContractOverrideFailsDuringRegistration()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRecoverability<Work>(options => options.JitterRatio = double.PositiveInfinity)));
        Assert.Equal("JitterRatio", error.ParamName);
    }

    [Fact]
    public async Task ConfiguredBackoffUsesTheRegisteredClockAndStopsAtTheCap()
    {
        var clock = new Clock();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Recoverability:InitialDelay"] = "00:00:00.010",
            ["Recoverability:MaxDelay"] = "00:00:00.070",
            ["Recoverability:BackoffMultiplier"] = "3",
            ["Recoverability:JitterRatio"] = "0",
            ["Recoverability:MaxRetries"] = "1"
        }).Build();
        var handler = new Handler { Failures = 4 };
        var services = Services(handler, clock);
        services.AddRoute66(config, routes => routes.UseRecoverability(options => options.MaxRetries = 4));
        await using var provider = services.BuildServiceProvider();
        using var retries = new MetricCollector<long>(provider.GetRequiredService<IMeterFactory>(),
            Route66Telemetry.MeterName, "route66.handler.retries");

        var task = Dispatch(provider);
        foreach (var expected in new[] { 10, 30, 70, 70 })
        {
            var delay = await clock.NextAsync();
            Assert.Equal(TimeSpan.FromMilliseconds(expected), delay.Duration);
            Assert.False(task.IsCompleted);
            delay.Elapse();
        }

        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, handler.Calls);
        retries.GetMeasurementSnapshot().Should().HaveCount(4).And.AllSatisfy(measurement =>
        {
            measurement.Value.Should().Be(1);
            measurement.Tags.Should().Contain("route66.message.type", typeof(Work).FullName)
                .And.Contain("error.type", typeof(IOException).FullName);
        });
    }

    [Fact]
    public async Task CancelDuringBackoffStopsBeforeTheNextAttempt()
    {
        var handler = new Handler { Failures = 5 };
        var clock = new Clock();
        var services = Services(handler, clock);
        services.AddRoute66(routes => routes.UseRecoverability());
        await using var provider = services.BuildServiceProvider();
        using var retries = new MetricCollector<long>(provider.GetRequiredService<IMeterFactory>(),
            Route66Telemetry.MeterName, "route66.handler.retries");
        using var stop = new CancellationTokenSource();

        var task = Dispatch(provider, stop.Token);
        var delay = await clock.NextAsync();
        Assert.InRange(delay.Duration.TotalMilliseconds, 80, 120);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(provider.GetRequiredService<FakeLogger<HandlerRunner>>().Collector.GetSnapshot(), log => log.Id.Id == 1010);
        Assert.Empty(retries.GetMeasurementSnapshot());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentDispatchesHaveIndependentRetryBudgets()
    {
        var clock = new Clock();
        var handler = new Handler { Failures = 2 };
        var services = Services(handler, clock);
        services.AddRoute66(routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 1;
            options.JitterRatio = 0;
        }));
        await using var provider = services.BuildServiceProvider();

        var first = Dispatch(provider);
        var second = Dispatch(provider);
        var wait1 = await clock.NextAsync();
        var wait2 = await clock.NextAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(100), wait1.Duration);
        Assert.Equal(wait1.Duration, wait2.Duration);
        wait2.Elapse();
        wait1.Elapse();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task ThrowingClassifierPreservesTheHandlerExceptionAndStops()
    {
        var handler = new Handler { Failures = 3 };
        var services = Services(handler, new Clock());
        services.AddRoute66(routes => routes.UseRecoverability(options =>
            options.ShouldRetry = _ => throw new InvalidOperationException("classifier")));
        await using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<IOException>(() => Dispatch(provider));
        Assert.Equal(1, handler.Calls);
        var logs = provider.GetRequiredService<FakeLogger<HandlerRunner>>().Collector.GetSnapshot();
        Assert.Single(logs, entry => entry.Id.Id == 1012);
        Assert.Single(logs, entry => entry.Id.Id == 1011);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailingDisposalNeverReplaysSuccessOrMasksPermanentRejection(bool reject)
    {
        var calls = new Handler();
        var services = new ServiceCollection();
        services.AddScoped<ICommandHandler<Work>>(_ => new FaultyScope(calls, reject));
        services.AddRoute66(routes => routes.UseRecoverability(options => options.InitialDelay = TimeSpan.Zero));
        await using var provider = services.BuildServiceProvider();

        if (reject)
        {
            await Assert.ThrowsAsync<DeadLetterMessageException>(() => Dispatch(provider));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => Dispatch(provider));
        }

        Assert.Equal(1, calls.Calls);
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

    private static Task Dispatch(IServiceProvider provider, CancellationToken token = default)
        => provider.GetRequiredService<HandlerRunner>().RunCommandHandlerAsync(new Work(), MessageMetadata.ForNewMessage(), token);

    public sealed record Work : ICommand;

    private sealed class Handler : ICommandHandler<Work>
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

    private sealed class FaultyScope(Handler handler, bool reject) : ICommandHandler<Work>, IAsyncDisposable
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
