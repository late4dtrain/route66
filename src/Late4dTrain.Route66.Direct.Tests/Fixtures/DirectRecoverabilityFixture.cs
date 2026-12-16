using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Direct.Tests.Fixtures;

public class DirectRecoverabilityFixture
{
    private Recorder _recorder = null!;
    private ServiceCollection _services = null!;
    private IConfiguration? _configuration;
    private Exception? _expected;
    private Exception? _thrown;
    private int _classifications;
    private int _firstDispatchCalls;
    private int _answer;

    public void GivenAFailingSaveWithoutRecoverability()
    {
        _expected = new IOException("unavailable");
        _recorder = new Recorder(_expected);
        _services = Services(_recorder);
    }

    public void GivenTwoTransientSaveFailures() =>
        RetryIoFailures(2, new IOException(), new IOException());

    public void GivenATransientThenAPermanentFailure()
    {
        _expected = new InvalidOperationException("invalid order");
        RetryIoFailures(3, new IOException(), _expected);
    }

    private void RetryIoFailures(int retries, params Exception[] failures)
    {
        _recorder = new Recorder(failures);
        _services = Services(_recorder, routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = retries;
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = exception => exception is IOException;
        }));
    }

    public void GivenAnExplicitRejectionAndAnAcceptingPredicate()
    {
        _expected = new DeadLetterMessageException("already withdrawn");
        _recorder = new Recorder(_expected);
        _services = Services(_recorder, routes => routes.UseRecoverability(options =>
        {
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = _ =>
            {
                _classifications++;
                return true;
            };
        }));
    }

    private static void RetryOnce(RecoverabilityOptions options)
    {
        options.MaxRetries = 1;
        options.InitialDelay = TimeSpan.Zero;
    }

    public void GivenOneRetryForAFailingSubscriber()
    {
        _recorder = new Recorder(new IOException());
        _services = Services(_recorder, routes => routes.UseRecoverability<Saved>(RetryOnce));
    }

    public void GivenRetriesAreDisabledOnlyForSaved()
    {
        _expected = new IOException("notification failed");
        _recorder = new Recorder(_expected);
        _services = Services(_recorder, routes =>
        {
            routes.UseRecoverability(options => options.InitialDelay = TimeSpan.Zero);
            routes.UseRecoverability<Saved>(options => options.Enabled = false);
        });
    }

    public void GivenOneRetryOnlyForRead()
    {
        _recorder = new Recorder(new IOException());
        _services = Services(_recorder, routes => routes.UseRecoverability<Read>(RetryOnce));
    }

    public void GivenAReplacementSavePolicyAndANonRetryingDefault()
    {
        _recorder = new Recorder(new IOException());
        _services = Services(_recorder, routes => routes.UseRecoverability<Save>(options => options.MaxRetries = 0));
        _services.AddRoute66(routes => routes.UseRecoverability<Save>(RetryOnce));
        _services.AddRoute66(routes => routes.UseRecoverability(options =>
        {
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = _ => false;
        }));
    }

    public void GivenConfigurationOverridesAnExistingPolicy()
    {
        _expected = new IOException("no more retries");
        _recorder = new Recorder(new IOException(), _expected);
        _services = Services(_recorder, routes => routes.UseRecoverability(options => options.MaxRetries = 0));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:Recoverability:MaxRetries"] = "1",
            ["Route66:Recoverability:InitialDelay"] = "00:00:00",
            ["Route66:Recoverability:OnExhaustion"] = "DeadLetter"
        }).Build();
        _services.AddRoute66(configuration.GetSection("Route66"));
    }

    public void GivenAMisspelledRetrySetting()
    {
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:Recoverability:MaxRetires"] = "1"
        }).Build();
    }

    public void WhenRegisteringTheConfiguration() =>
        _thrown = Record.Exception(() => new ServiceCollection().AddRoute66(_configuration!.GetSection("Route66")));

    private ServiceProvider Build() => _services.BuildServiceProvider(validateScopes: true);

    public async Task WhenSendingAFailingSave()
    {
        await using var provider = Build();
        _thrown = await Record.ExceptionAsync(() => provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));
    }

    public async Task WhenSavingInAParentConversation()
    {
        await using var provider = Build();
        using var parent = MessageScope.BeginHandling(new MessageMetadata("parent", "conversation", null));
        await provider.GetRequiredService<ICommandRouter>().SendAsync(new Save());
    }

    public async Task WhenPublishingSaved()
    {
        await using var provider = Build();
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Saved());
    }

    public async Task WhenPublishingThenSaving()
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IRoute66Router>();
        _thrown = await Record.ExceptionAsync(() => router.PublishAsync(new Saved()));
        _firstDispatchCalls = _recorder.Attempts.Count;
        _recorder.Failures.Enqueue(new IOException());
        await router.SendAsync(new Save());
    }

    public async Task WhenQueryingThenSaving()
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IRoute66Router>();
        _answer = await router.QueryAsync<Read, int>(new Read());
        FailNextDispatch("unrelated command");
        _thrown = await Record.ExceptionAsync(() => router.SendAsync(new Save()));
    }

    public async Task WhenSavingThenQuerying()
    {
        await using var provider = Build();
        var router = provider.GetRequiredService<IRoute66Router>();
        await router.SendAsync(new Save());
        FailNextDispatch("no query retries");
        _thrown = await Record.ExceptionAsync(() => router.QueryAsync<Read, int>(new Read()));
    }

    private void FailNextDispatch(string message)
    {
        _firstDispatchCalls = _recorder.Attempts.Count;
        _expected = new IOException(message);
        _recorder.Failures.Enqueue(_expected);
    }

    public async Task WhenRunningAFailingQuery()
    {
        await using var provider = Build();
        _thrown = await Record.ExceptionAsync(() => provider.GetRequiredService<IQueryRouter>().QueryAsync<Read, int>(new Read()));
    }

    public void ThenTheOriginalFailureEscapes() => _thrown.ShouldBeSameAs(_expected);

    public void AndTheAttemptCountIs(int count) => _recorder.Attempts.Count.ShouldBe(count);

    public void AndThePredicateWasNeverCalled() => _classifications.ShouldBe(0);

    public void ThenThreeFreshScopesWereDisposed()
    {
        _recorder.Attempts.Count.ShouldBe(3);
        _recorder.Attempts.Select(attempt => attempt.Handler).ShouldBeUnique();
        _recorder.Attempts.Select(attempt => attempt.Scope).ShouldBeUnique();
        _recorder.Attempts.ShouldAllBe(attempt => attempt.Scope.Disposed);
    }

    public void AndAllAttemptsKeptTheMessageAndConversation()
    {
        _recorder.Attempts.Select(attempt => attempt.MessageId).Distinct().ShouldHaveSingleItem().ShouldNotBe("parent");
        _recorder.Attempts.ShouldAllBe(attempt => attempt.CorrelationId == "conversation" && attempt.CausationId == "parent");
    }

    public void ThenBothSubscribersRanInOrderOnEachAttempt() =>
        _recorder.Attempts.Select(attempt => attempt.Handler.GetType()).ShouldBe(
            new[] { typeof(Observer), typeof(Handler), typeof(Observer), typeof(Handler) });

    public void AndOnlySubscribersInTheSameAttemptSharedAScope()
    {
        var calls = _recorder.Attempts;
        calls[0].Scope.ShouldBeSameAs(calls[1].Scope);
        calls[2].Scope.ShouldBeSameAs(calls[3].Scope);
        calls[0].Scope.ShouldNotBeSameAs(calls[2].Scope);
    }

    public void AndAllAttemptsUsedTheSameMessageId() =>
        _recorder.Attempts.Select(attempt => attempt.MessageId).Distinct().ShouldHaveSingleItem();

    public void AndOnlyTheCommandWasRetried()
    {
        _firstDispatchCalls.ShouldBe(2);
        _recorder.Attempts.Count.ShouldBe(4);
    }

    public void ThenTheQuerySucceededInAFreshScope()
    {
        _answer.ShouldBe(42);
        _firstDispatchCalls.ShouldBe(2);
        _recorder.Attempts[0].Scope.ShouldNotBeSameAs(_recorder.Attempts[1].Scope);
    }

    public void ThenTheCommandSucceededOnItsRetry() => _firstDispatchCalls.ShouldBe(2);

    public void AndTheNextDispatchFailedWithoutRetry()
    {
        _thrown.ShouldBeSameAs(_expected);
        _recorder.Attempts.Count.ShouldBe(3);
    }

    public void ThenTheErrorNamesTheUnknownSetting() =>
        _thrown.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("Route66:Recoverability:MaxRetires", Case.Sensitive);

    internal static ServiceCollection Services(Recorder recorder, Action<Route66Builder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(recorder);
        services.AddScoped<AttemptScope>();
        services.AddScoped<ICommandHandler<Save>, Handler>();
        services.AddScoped<IQueryHandler<Read, int>, Handler>();
        services.AddScoped<IEventHandler<Saved>, Observer>();
        services.AddScoped<IEventHandler<Saved>, Handler>();
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct =>
            {
                direct.Send<Save>();
                direct.Query<Read>();
                direct.Publish<Saved>();
            });
            configure?.Invoke(routes);
        });
        return services;
    }

    public sealed record Save : ICommand;
    public sealed record Read : IQuery<int>;
    public sealed record Saved : IEvent;

    public sealed class AttemptScope : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public sealed record Attempt(object Handler, AttemptScope Scope, string MessageId, string CorrelationId, string? CausationId);

    public sealed class Recorder(params Exception[] failures)
    {
        public Queue<Exception> Failures { get; } = new(failures);
        public List<Attempt> Attempts { get; } = new();

        public void Handle(Attempt attempt)
        {
            Attempts.Add(attempt);
            if (Failures.TryDequeue(out var failure))
            {
                throw failure;
            }
        }
    }

    public sealed class Observer(Recorder recorder, AttemptScope scope) : IEventHandler<Saved>
    {
        public Task HandleAsync(IMessageContext<Saved> context, CancellationToken cancellationToken)
        {
            recorder.Attempts.Add(new Attempt(this, scope, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }
    }

    public sealed class Handler(Recorder recorder, AttemptScope scope) :
        ICommandHandler<Save>, IEventHandler<Saved>, IQueryHandler<Read, int>
    {
        public async Task HandleAsync(IMessageContext<Save> context, CancellationToken cancellationToken)
        {
            await Task.Yield();
            recorder.Handle(new Attempt(this, scope, context.MessageId, context.CorrelationId, context.CausationId));
        }

        public Task HandleAsync(IMessageContext<Saved> context, CancellationToken cancellationToken)
        {
            recorder.Handle(new Attempt(this, scope, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.CompletedTask;
        }

        public Task<int> HandleAsync(IQueryContext<Read> context, CancellationToken cancellationToken)
        {
            recorder.Handle(new Attempt(this, scope, context.MessageId, context.CorrelationId, context.CausationId));
            return Task.FromResult(42);
        }
    }
}
