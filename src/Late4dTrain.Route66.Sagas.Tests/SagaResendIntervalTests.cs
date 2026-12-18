using System.Globalization;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaResendIntervalTests
{
    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:02")]
    [InlineData("-00:00:00.001")]
    [InlineData("00:00:00.0009999")]
    [InlineData("49.17:02:47.295")]
    public void UseSagas_RejectsUnsupportedDelaysFromConfigurationAndCode(string value)
    {
        var interval = TimeSpan.Parse(value, CultureInfo.InvariantCulture);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sagas:UnsentMessageResendInterval"] = value })
            .Build();

        var configured = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddRoute66(config, routes => routes.UseSagas(sagas => sagas.UseInMemoryStore())));
        var explicitSetting = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddRoute66(routes => routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.UnsentMessageResendInterval = interval;
            })));

        Assert.Equal(nameof(Route66SagaOptions.UnsentMessageResendInterval), configured.ParamName);
        Assert.Equal(configured.ParamName, explicitSetting.ParamName);
        Assert.Equal(interval, configured.ActualValue);
        Assert.Equal(interval, explicitSetting.ActualValue);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(4_294_967_294L)]
    public async Task HostedResender_WaitsForTheConfiguredIntervalBeforeItsFirstSweep(long milliseconds)
    {
        var clock = new ManualClock();
        var store = new RecordingStore();
        var interval = TimeSpan.FromMilliseconds(milliseconds);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddRoute66(routes => routes.UseSagas(sagas =>
        {
            sagas.UnsentMessageResendInterval = interval;
            sagas.UseStore(_ => store);
            sagas.Add<SagaConfigurationFixture.CheckoutSaga, SagaConfigurationFixture.CheckoutState>()
                .StartsWith<SagaConfigurationFixture.OrderPlaced>(message => message.OrderId);
        }));
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<IHostedService>();
        var probe = provider.GetRequiredService<IWorkerProbe>();
        Assert.Equal(interval, probe.Interval);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var delay = await clock.FirstDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(interval, delay.Duration);
            Assert.False(store.FirstCutoff.Task.IsCompleted);
            Assert.Null(probe.Read().LastSuccess);
            delay.Elapse();
            Assert.Equal(DateTimeOffset.UnixEpoch, await store.FirstCutoff.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await clock.SecondDelay.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(clock.GetUtcNow(), probe.Read().LastSuccess);
            Assert.Null(probe.Read().LastProgress);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private TimeSpan? _resendInterval;
        public TaskCompletionSource<(TimeSpan Duration, Action Elapse)> FirstDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondDelay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Keep the timer dormant until the test advances the clock.
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            // Ignore budget timers for individual store reads.
            if (_resendInterval == dueTime) SecondDelay.TrySetResult();
            _resendInterval ??= dueTime;
            FirstDelay.TrySetResult((dueTime, () =>
            {
                _now += dueTime;
                callback(state);
            }
            ));
            return timer;
        }
    }

    private sealed class RecordingStore : InMemorySagaStateStore, ISagaPageQuery
    {
        public TaskCompletionSource<DateTimeOffset> FirstCutoff { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<SagaKeyPage> ISagaPageQuery.ReadPageAsync(string name, SagaPageKind kind, DateTimeOffset cutoff,
            string? afterKey, string? continuation, int limit, CancellationToken token)
        {
            if (kind == SagaPageKind.Pending) FirstCutoff.TrySetResult(cutoff);
            return Task.FromResult(new SagaKeyPage([], false));
        }
    }
}
