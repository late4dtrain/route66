using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Outbox.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Late4dTrain.Route66.Outbox.Tests.Fixtures.SavedContractFixture;

namespace Late4dTrain.Route66.Outbox.Tests;

public class SavedContractTests
{
    [MessageType("shop.adjustment")]
    private sealed record Adjustment : IEvent;
    [MessageType("shop.adjustment")]
    private sealed record AnotherAdjustment : IEvent;

    [Theory]
    [AutoData]
    public void SavedEventsUpgradeOnlyThroughRegisteredOutgoingMigrations(Guid id)
    {
        var store = new InMemoryOutboxStore();
        new SavedContractFixture(() => store, id).Run();
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("retained")]
    [InlineData("unregistered")]
    public void AmbiguousOrMissingRoutesCannotStartTheWorker(string failure)
    {
        var services = new ServiceCollection();
        void Configure() => services.AddRoute66(routes =>
        {
            if (failure != "unregistered") routes.UseDirect(direct => direct.Publish<NewOrder>());
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                options.MapSavedEvent<NewOrder>(failure == "retained" ? "shop.order.v2" : Previous);
                if (failure == "duplicate") options.MapSavedEvent<NewOrder>(Previous);
            });
        });
        if (failure == "duplicate")
        {
            Assert.Throws<InvalidOperationException>(Configure);
            return;
        }
        Configure();
        using var service = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => service.GetRequiredService<OutboxDispatcher>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyCollisionsOnTheSelectedSavedRoutePreventStartup(bool ambiguousTarget)
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:shop");
            routes.UseDirect(direct =>
            {
                direct.Publish<NewOrder>();
                direct.Publish<Adjustment>();
                direct.Publish<AnotherAdjustment>();
            });
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                if (ambiguousTarget) options.MapSavedEvent<Adjustment>(Previous);
                else options.MapSavedEvent<NewOrder>(Previous);
            });
        });
        using var provider = services.BuildServiceProvider();
        if (ambiguousTarget)
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<OutboxDispatcher>());
        else
            provider.GetRequiredService<OutboxDispatcher>().ShouldNotBeNull();
    }

    [Theory]
    [AutoData]
    public async Task ABlockedSavedMessageConverterCannotOutliveTheDeliveryBudget(Guid id)
    {
        var services = new ServiceCollection();
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(3);
        var timeout = TimeSpan.FromSeconds(1);
        services.AddSingleton<TimeProvider>(clock);
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri($"urn:shop:{id:N}");
            routes.UseDirect(direct => direct.Publish<NewOrder>());
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                options.DeliveryTimeout = timeout;
                options.MaxDeliveryAttempts = 1;
                options.MapSavedEvent<NewOrder>(Previous, _ =>
                {
                    entered.TrySetResult();
                    release.Task.GetAwaiter().GetResult();
                    return new NewOrder(41);
                });
            });
        });
        await using var service = services.BuildServiceProvider();
        var worker = service.GetRequiredService<OutboxDispatcher>();
        using var input = new StreamReader(typeof(SavedContractFixture).Assembly.GetManifestResourceStream("Phase3Batch.json")!);
        await using (var receipt = (await worker.Store.BeginAsync(worker.Owner, "original", default)).ShouldNotBeNull())
            await receipt.CommitAsync(await input.ReadToEndAsync(), null, [], default);
        var draining = Task.Run(() => worker.DrainAsync());
        try
        {
            await entered.Task.WaitAsync(limit);
            clock.Advance(timeout);
            (await draining.WaitAsync(limit)).ShouldBe(1);
            var failure = (await service.GetRequiredService<OutboxRecovery>().ListAsync()).ShouldHaveSingleItem();
            failure.MessageId.ShouldBe("ordinary");
            failure.Attempts.ShouldBe(1);
        }
        finally
        {
            release.TrySetResult();
            await draining.WaitAsync(limit);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("format")]
    [InlineData("cancelled_converter")]
    [InlineData("cancelled_worker")]
    public async Task ConversionFailuresQuarantineTheOriginalMessageUnlessTheWorkerIsStopping(string error)
    {
        var services = new ServiceCollection();
        var calls = 0;
        using var stopping = new CancellationTokenSource();
        services.AddLogging(logging => logging.AddFakeLogging());
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:shop");
            routes.UseDirect(direct => direct.Publish<NewOrder>());
            routes.UseOutbox(options =>
            {
                options.UseInMemoryStore();
                options.MaxDeliveryAttempts = 1;
                options.MapSavedEvent<NewOrder>(Previous, _ =>
                {
                    calls++;
                    if (error == "cancelled_worker") stopping.Cancel();
                    return error switch
                    {
                        "null" => null!,
                        "format" => throw new FormatException("private payload"),
                        _ => throw new OperationCanceledException("private payload")
                    };
                });
            });
        });
        await using var service = services.BuildServiceProvider();
        var worker = service.GetRequiredService<OutboxDispatcher>();
        using var input = new StreamReader(typeof(SavedContractFixture).Assembly.GetManifestResourceStream("Phase3Batch.json")!);
        await using (var receipt = (await worker.Store.BeginAsync(worker.Owner, "original", default)).ShouldNotBeNull())
        {
            await receipt.CommitAsync(await input.ReadToEndAsync(), null, [], default);
        }
        if (error == "cancelled_worker")
        {
            var cancellation = await Assert.ThrowsAsync<OperationCanceledException>(() => worker.DrainAsync(stopping.Token));
            cancellation.CancellationToken.ShouldBe(stopping.Token);
            (await service.GetRequiredService<OutboxRecovery>().ListAsync()).ShouldBeEmpty();
            service.GetFakeLogCollector().GetSnapshot().ShouldNotContain(record => record.Id.Id == 6002);
            return;
        }
        (await worker.DrainAsync(stopping.Token)).ShouldBe(1);
        calls.ShouldBe(1);
        var failure = (await service.GetRequiredService<OutboxRecovery>().ListAsync()).ShouldHaveSingleItem();
        failure.MessageId.ShouldBe("ordinary");
        failure.NextIndex.ShouldBe(0);
        failure.Reason.ShouldBe("invalid_snapshot");
        var warning = service.GetFakeLogCollector().GetSnapshot().Where(record => record.Id.Id == 6002).ShouldHaveSingleItem();
        warning.Exception.ShouldBeOfType<JsonException>().ToString().ShouldNotContain("private payload");
    }
}
