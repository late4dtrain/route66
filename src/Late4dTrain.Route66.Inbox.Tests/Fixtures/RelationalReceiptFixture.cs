using System.Data.Common;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Inbox.Tests.Fixtures;

// Exercise the four installed SQL providers through their public contracts. Each scenario
// owns a new table, including when the rest of the suite uses the application's defaults.
internal sealed class RelationalReceiptFixture(Func<DbConnection> connect, string table) : IAsyncDisposable
{
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly string _largeBatch = new('λ', 6000);
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private CancellationToken Token => _timeout.Token;
    private ServiceProvider _provider = null!;
    private IInboxStore? _inbox;
    private IOutboxStore? _outbox;
    private bool _afterRollback;
    private bool _afterCommit;
    private IAsyncDisposable? _duplicate;

    public async Task GivenTwoConcurrentInitializers(Action<Route66Builder> register)
    {
        var services = new ServiceCollection();
        services.AddRoute66(register);
        _provider = services.BuildServiceProvider(validateScopes: true);
        _inbox = _provider.GetService<IInboxStore>();
        _outbox = _provider.GetService<IOutboxStore>();
        await Task.WhenAll(InitializeAsync(), InitializeAsync());
    }

    public async Task WhenOneAttemptRollsBackAndAnotherCommits()
    {
        await using (var attempt = await BeginAsync())
        {
            attempt.ShouldNotBeNull();
        }

        _afterRollback = await IsCommittedAsync();
        await using (var attempt = await BeginAsync())
        {
            if (_inbox is not null)
            {
                await attempt.ShouldNotBeNull().ShouldBeAssignableTo<IInboxTransaction>().CommitAsync(Token);
            }
            else
            {
                await attempt.ShouldNotBeNull().ShouldBeAssignableTo<IOutboxTransaction>().CommitAsync(_largeBatch, null, [], Token);
            }
        }

        // Repeated provisioning must preserve existing data.
        await InitializeAsync();
        _afterCommit = await IsCommittedAsync();
        _duplicate = await BeginAsync();
    }

    public async Task ThenOnlyTheCommitSurvives()
    {
        _afterRollback.ShouldBeFalse();
        _afterCommit.ShouldBeTrue();
        _duplicate.ShouldBeNull();
        Convert.ToInt32(await ExecuteAsync($"SELECT COUNT(*) FROM {table}")).ShouldBe(1);
        if (_outbox is not null)
        {
            (await PurgeAsync()).ShouldBe(0);
            var batch = (await _outbox.ClaimAsync(_owner, _id, TimeSpan.FromMinutes(1), Token)).ShouldNotBeNull();
            batch.Payload.ShouldBe(_largeBatch);
            (await _outbox.AdvanceAsync(batch, 2, true, Token)).ShouldBeFalse();
            (await _outbox.AdvanceAsync(batch, 1, true, Token)).ShouldBeTrue();
        }
    }

    public async Task ThenOnlyTheCompletedReceiptCanExpire()
    {
        (await PurgeAsync()).ShouldBe(1);
        (await IsCommittedAsync()).ShouldBeFalse();
    }

    private Task InitializeAsync() => _inbox?.InitializeAsync(Token) ?? _outbox!.InitializeAsync(Token);

    private async Task<IAsyncDisposable?> BeginAsync() => _inbox is not null
        ? await _inbox.BeginAsync(_owner, _id, Token)
        : await _outbox!.BeginAsync(_owner, _id, Token);

    private Task<bool> IsCommittedAsync() => _inbox is not null
        ? ((IInboxReceiptLookup)_inbox).IsCommittedAsync(_owner, _id, Token)
        : ((IOutboxReceiptLookup)_outbox!).IsCommittedAsync(_owner, _id, Token);

    private Task<int> PurgeAsync() => _inbox?.PurgeAsync(_owner, TimeSpan.Zero, 1, Token)
        ?? _outbox!.PurgeAsync(_owner, TimeSpan.Zero, 1, Token);

    private async Task<object?> ExecuteAsync(string sql)
    {
        await using var connection = connect();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _timeout.Dispose();
        if (_duplicate is not null)
        {
            await _duplicate.DisposeAsync();
        }

        if (_provider is not null)
        {
            await _provider.DisposeAsync();
            await ExecuteAsync($"DROP TABLE IF EXISTS {table}");
        }
    }
}
