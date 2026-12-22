using System.Security.Claims;
using System.Text.Json;
using AutoFixture.Xunit2;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static Late4dTrain.Route66.Operations.Tests.Management.Incident;

namespace Late4dTrain.Route66.Operations.Tests.Management;

public class AuthorizationTests
{
    [Theory]
    [InlineAutoData("named")]
    [InlineAutoData("unnamed")]
    [InlineAutoData("different-owner")]
    [InlineAutoData("different-endpoint")]
    public async Task AStatusOnlyBindingNeedsNoRecoveryStoreAndCannotCrossScopes(string mode, Guid id)
    {
        var physical = id.ToString();
        var name = mode == "unnamed" ? null : mode == "different-endpoint" ? Notifications : Board;
        var services = new ServiceCollection().AddSingleton<IReceiverProbe>(new Receiver(physical, name));
        services.AddRoute66Operations(mode == "different-owner" ? "different" : Owner, options =>
        {
            if (name is null) options.UnnamedReceiver(Board, physical);
            else options.Receiver(Board, name);
        });
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        var management = new Route66Management([new ObservedEndpoint(Owner, Board, Board)], Authorize, monitor);
        var status = await management.StatusAsync(Operator, Owner, Board);
        status.Status.ShouldBe(mode is "named" or "unnamed" ? "Healthy" : "Unknown");
        JsonSerializer.Serialize(status).ShouldNotContain(physical);
        (await Assert.ThrowsAsync<ManagementException>(() => management.ListFailedAsync(Operator, Owner, Board)))
            .Failure.ShouldBe(ManagementFailure.NotFound);
    }

    private sealed class Receiver(string physical, string? name) : IReceiverProbe
    {
        public string? EndpointId => name;
        public ReceiverSnapshot Snapshot { get; } = new(physical, ReceiverState.Active, DateTimeOffset.UtcNow, ReceiverCause.None);
        public int ActiveCallbacks => 0;
    }

    [Theory]
    [InlineAutoData("current")]
    [InlineAutoData("different-owner")]
    [InlineAutoData("different-endpoint")]
    public async Task ARecoveryAliasCannotExposeAnUnrelatedCachedObservation(string mode, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var endpoint = mode == "different-endpoint" ? Notifications : Board;
        const string alias = "cached-receiver";
        var services = new ServiceCollection().AddSingleton<IReceiverProbe>(new Receiver(id.ToString(), endpoint));
        services.AddRoute66Operations(mode == "different-owner" ? "other" : Owner, options => options.Receiver(alias, endpoint));
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<OperationsMonitor>();
        await monitor.PollAsync(default);
        var target = new RecoveryManagementEndpoint(Owner, Board, incident.Worker, alias);
        var management = new Route66Management([target], Authorize, monitor);
        var status = await management.StatusAsync(Operator, Owner, Board);
        status.Status.ShouldBe(mode == "current" ? "Healthy" : "Unknown");
        JsonSerializer.Serialize(status).ShouldNotContain(id.ToString());
    }

    [Theory]
    [InlineAutoData("other-owner")]
    [InlineAutoData("other-endpoint")]
    [InlineAutoData("anonymous")]
    [InlineAutoData("revoked")]
    [InlineAutoData("read-only")]
    [InlineAutoData("stale")]
    [InlineAutoData("missing")]
    public async Task RequestsCannotChangeAnotherEndpointOrStaleWork(string mode, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var item = incident.Item;
        var management = mode == "read-only"
            ? new Route66Management([new RecoveryManagementEndpoint(Owner, Board, incident.Worker)], Authorize)
            : incident.Management;
        var actor = mode switch
        {
            "anonymous" => new ClaimsPrincipal(),
            "revoked" => Caller("on-call", ManagementPermission.Inspect),
            _ => Operator
        };
        var error = await Assert.ThrowsAsync<ManagementException>(() => management.ResumeAsync(actor,
            mode == "other-owner" ? "other" : Owner, mode == "other-endpoint" ? Notifications : Board,
            mode == "missing" ? new string('0', 64) : item.RecordId, mode == "stale" ? "stale" : item.Revision, Operation, Reason));
        error.Failure.ShouldBe(mode == "stale" ? ManagementFailure.Conflict : ManagementFailure.NotFound);
        var saved = (await incident.Worker.PreviewAsync(item.RecordId)).ShouldNotBeNull();
        saved.Audit.ShouldBeEmpty();
        saved.Revision.ShouldBe(item.Revision);
        (await incident.Worker.DrainAsync()).ShouldBe(0);
    }

    [Theory]
    [InlineAutoData(63, 'A', false)]
    [InlineAutoData(64, 'a', false)]
    [InlineAutoData(64, 'G', true)]
    public async Task MalformedRecoveryKeysCannotPreviewOrResumeWork(int length, char value, bool cancelled, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var endpoint = new RecoveryManagementEndpoint(Owner, Board, incident.Worker);
        var key = new string(value, length);
        var token = new CancellationToken(cancelled);

        (await endpoint.PreviewAsync(key, token)).ShouldBeNull();
        var error = await Assert.ThrowsAsync<ManagementException>(() =>
            endpoint.ResumeAsync(key, incident.Item.Revision, Operation, Reason, "on-call", token));
        error.Failure.ShouldBe(ManagementFailure.NotFound);
        var saved = (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull();
        saved.Audit.ShouldBeEmpty();
        saved.Revision.ShouldBe(incident.Item.Revision);
    }

    [Theory]
    [InlineAutoData("actor")]
    [InlineAutoData("reason")]
    public async Task InvalidTextCannotChangeAnAuditDecisionDuringSerialization(string field, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var item = incident.Item;
        var actor = field == "actor" ? Caller("\ud800", ManagementPermission.Resume) : Operator;
        var error = await Assert.ThrowsAsync<ManagementException>(() => incident.Management.ResumeAsync(
            actor, Owner, Board, item.RecordId, item.Revision, Operation, field == "reason" ? "\ud800" : Reason));
        error.Failure.ShouldBe(field == "actor" ? ManagementFailure.NotFound : ManagementFailure.InvalidRequest);
        (await incident.Worker.PreviewAsync(item.RecordId)).ShouldNotBeNull().Audit.ShouldBeEmpty();
    }

    [Theory]
    [InlineAutoData("operator")]
    [InlineAutoData("reason")]
    [InlineAutoData("revision")]
    public async Task AnOperationCannotBeReusedWithDifferentArguments(string change, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var item = incident.Item;
        var accepted = await Task.WhenAll(incident.ResumeAsync(), incident.ResumeAsync());
        accepted[0].Revision.ShouldBe(accepted[1].Revision);
        var actor = change == "operator" ? Caller("other", ManagementPermission.Resume) : Operator;
        var error = await Assert.ThrowsAsync<ManagementException>(() => incident.Management.ResumeAsync(actor, Owner, Board,
            item.RecordId, change == "revision" ? "new" : item.Revision, Operation, change == "reason" ? "different" : Reason));
        error.Failure.ShouldBe(ManagementFailure.Conflict);
        (await incident.Worker.PreviewAsync(item.RecordId)).ShouldNotBeNull().Audit.ShouldHaveSingleItem();
    }

    [Theory]
    [AutoData]
    public async Task PagesNeverExposeAnotherSubscriptionsRecordsOrCursor(Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        for (var i = 0; i < 102; i++) await incident.ImportAsync(Notifications, i.ToString());
        await incident.ImportAsync(Board, "second");
        var management = incident.Management;
        var first = await management.ListFailedAsync(Operator, Owner, Board, limit: 1);
        first.Next.ShouldNotBeNull().ShouldNotContain(first.Items.ShouldHaveSingleItem().RecordId);
        var last = await management.ListFailedAsync(Operator, Owner, Board, first.Next, 10);
        var other = last.Items.ShouldHaveSingleItem();
        other.RecordId.ShouldNotBe(first.Items.Single().RecordId);
        last.Next.ShouldBeNull();
        JsonSerializer.Serialize(last).ShouldNotContain("private");
        var hidden = (await incident.Worker.ListQuarantinedAsync(Notifications, limit: 1)).ShouldHaveSingleItem();
        var denied = await Assert.ThrowsAsync<ManagementException>(() =>
            management.PreviewAsync(Operator, Owner, Board, hidden.Key));
        denied.Failure.ShouldBe(ManagementFailure.NotFound);
        var mismatch = await Assert.ThrowsAsync<ManagementException>(() =>
            management.ResumeAsync(Operator, Owner, Board, hidden.Key, hidden.Revision, Operation, Reason));
        mismatch.Failure.ShouldBe(ManagementFailure.NotFound);
        (await incident.Worker.PreviewAsync(hidden.Key)).ShouldNotBeNull().Audit.ShouldBeEmpty();
    }

    [Theory]
    [InlineAutoData("alias")]
    [InlineAutoData("endpoint")]
    [InlineAutoData("owner")]
    [InlineAutoData("tampered")]
    [InlineAutoData("record")]
    [InlineAutoData("short")]
    [InlineAutoData("long")]
    public async Task EvenAnAuthorisedInspectorCannotReuseACursorOutsideItsScope(string mode, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var first = await incident.Management.ListFailedAsync(Operator, Owner, Board, limit: 1);
        var cursor = first.Next.ShouldNotBeNull();
        cursor.Length.ShouldBe(128);
        var alias = mode == "alias" ? "other" : Owner;
        var endpoint = mode == "endpoint" ? Notifications : Board;
        await using var other = new Incident(Guid.NewGuid());
        await other.GivenOnlyTheBoardFailed();
        var worker = mode == "owner" ? other.Worker : incident.Worker;
        var management = new Route66Management([new RecoveryManagementEndpoint(alias, endpoint, worker)],
            (_, _, _, _, _) => ValueTask.FromResult<string?>("inspector"));
        if (mode == "tampered") cursor = (cursor[0] == 'x' ? 'y' : 'x') + cursor[1..];
        if (mode == "record") cursor = first.Items.Single().RecordId;
        if (mode == "short") cursor = cursor[..^1];
        if (mode == "long") cursor += "x";
        var error = await Assert.ThrowsAsync<ManagementException>(() =>
            management.ListFailedAsync(Operator, alias, endpoint, cursor));
        error.Failure.ShouldBe(ManagementFailure.InvalidRequest);
    }

    [Theory]
    [AutoData]
    public async Task ImportsRequireTheOriginalSourceOwnerAndAnIndependentGrant(Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var importer = new Importer(incident.Worker);
        var target = new RecoveryManagementEndpoint(Owner, Board, incident.Worker, importSource: "native", importer: importer);
        var management = new Route66Management([target], Authorize, allowImport: true);
        var actor = Caller("on-call", ManagementPermission.Import);
        Assert.Throws<ArgumentException>(() => new RecoveryManagementEndpoint(Owner, Notifications, incident.Worker,
            importSource: "native", importer: importer));
        await using var other = new Incident(Guid.NewGuid());
        await other.GivenOnlyTheBoardFailed();
        Assert.Throws<ArgumentException>(() => new RecoveryManagementEndpoint(Owner, Board, other.Worker,
            importSource: "native", importer: importer));
        await Assert.ThrowsAsync<ManagementException>(() => management.ImportAsync(Operator, Owner, Board, "native", 1));
        await Assert.ThrowsAsync<ManagementException>(() => management.ImportAsync(actor, Owner, Board, "elsewhere", 1));
        await Assert.ThrowsAsync<ManagementException>(() => management.ImportAsync(actor, Owner, Board, "native", 101));
        await Assert.ThrowsAsync<ManagementException>(() => management.ListFailedAsync(actor, Owner, Board));
        importer.Calls.ShouldBe(0);
        (await management.ImportAsync(actor, Owner, Board, "native", 2)).ShouldBe(2);
        importer.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task CancellationCallbacksCannotHoldTheRequestOpenOrRevealBoundEndpoints(bool disconnect, Guid id)
    {
        var waiting = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new ObservedEndpoint(Owner, Board, "board");
        var management = new Route66Management([target], (_, _, _, _, token) =>
        {
            token.Register(() => waiting.Task.Wait(TimeSpan.FromSeconds(5)));
            entered.SetResult();
            return new ValueTask<string?>(waiting.Task);
        }, maxConcurrent: 1, timeout: TimeSpan.FromMilliseconds(500));
        using var stop = new CancellationTokenSource();
        var request = management.StatusAsync(Operator, Owner, Board, stop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (disconnect)
            {
                await Task.Run(stop.Cancel).WaitAsync(TimeSpan.FromSeconds(2));
                await Assert.ThrowsAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            else
            {
                var error = await Assert.ThrowsAsync<ManagementException>(() => request.WaitAsync(TimeSpan.FromSeconds(2)));
                error.Failure.ShouldBe(ManagementFailure.TimedOut);
            }
            foreach (var owner in new[] { Owner, id.ToString("N") })
            {
                var busy = await Assert.ThrowsAsync<ManagementException>(() => management.StatusAsync(Operator, owner, Board));
                busy.Failure.ShouldBe(ManagementFailure.Busy);
            }
        }
        finally
        {
            waiting.TrySetResult(null);
        }
    }

    [Theory]
    [InlineAutoData("cancel")]
    [InlineAutoData("async")]
    [InlineAutoData("sync")]
    public async Task ASlowAuthorizerCannotQueueWorkOrCommitAfterTimeout(string mode, Guid id)
    {
        await using var incident = new Incident(id);
        await incident.GivenOnlyTheBoardFailed();
        var grant = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim(false);
        var target = new RecoveryManagementEndpoint(Owner, Board, incident.Worker);
        var management = new Route66Management([target], (_, _, _, _, _) =>
        {
            entered.TrySetResult();
            if (mode == "sync" && !unblock.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException();
            return new ValueTask<string?>(grant.Task);
        }, allowResume: true, maxConcurrent: 1, timeout: TimeSpan.FromMilliseconds(400));
        using var stop = new CancellationTokenSource();
        var request = management.ResumeAsync(Operator, Owner, Board, incident.Item.RecordId, incident.Item.Revision,
            Operation, Reason, stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (mode == "cancel")
        {
            stop.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => request);
        }
        else
        {
            (await Assert.ThrowsAsync<ManagementException>(() => request)).Failure.ShouldBe(ManagementFailure.TimedOut);
        }
        (await Assert.ThrowsAsync<ManagementException>(() => management.StatusAsync(Operator, Owner, Board)))
            .Failure.ShouldBe(ManagementFailure.Busy);
        unblock.Set();
        grant.SetResult("on-call");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (true)
        {
            try
            {
                (await management.StatusAsync(Operator, Owner, Board, deadline.Token)).Status.ShouldBe("Unknown");
                break;
            }
            catch (ManagementException error) when (error.Failure == ManagementFailure.Busy)
            {
                await Task.Delay(5, deadline.Token);
            }
        }
        (await incident.Worker.PreviewAsync(incident.Item.RecordId)).ShouldNotBeNull().Audit.ShouldBeEmpty();
    }

    private sealed class Importer(IBrokerRecovery recovery) : IDeadLetterImporter
    {
        public string EndpointId => Board;
        public IBrokerRecovery Recovery => recovery;
        public int Calls { get; private set; }
        public Task<int> ImportAsync(int maximum, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(maximum);
        }
    }
}
