using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectRecoverabilityTests
{
    [Fact]
    public async Task Send_WithoutRecoverability_PropagatesTheFirstFailure()
    {
        var failure = new IOException("unavailable");
        var recorder = new Recorder(failure);
        await using var provider = Services(recorder).BuildServiceProvider(validateScopes: true);

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));

        Assert.Same(failure, thrown);
        Assert.Single(recorder.Attempts);
    }

    [Fact]
    public async Task Send_RetriesInFreshScopesWithTheSameMessageAndConversation()
    {
        var recorder = new Recorder(new IOException(), new IOException());
        await using var provider = Services(recorder, routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 2;
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = exception => exception is IOException;
        })).BuildServiceProvider(validateScopes: true);

        using (MessageScope.BeginHandling(new MessageMetadata("parent", "conversation", null)))
        {
            await provider.GetRequiredService<ICommandRouter>().SendAsync(new Save());
        }

        recorder.Attempts.Should().HaveCount(3);
        recorder.Attempts.Select(attempt => attempt.Handler).Should().OnlyHaveUniqueItems();
        recorder.Attempts.Select(attempt => attempt.Scope).Should().OnlyHaveUniqueItems();
        var messageId = Assert.Single(recorder.Attempts.Select(attempt => attempt.MessageId).Distinct());
        Assert.NotEqual("parent", messageId);
        Assert.All(recorder.Attempts, attempt =>
        {
            Assert.True(attempt.Scope.Disposed);
            Assert.Equal("conversation", attempt.CorrelationId);
            Assert.Equal("parent", attempt.CausationId);
        });
    }

    [Theory]
    [InlineData(RetryExhaustionAction.DeadLetter)]
    [InlineData(RetryExhaustionAction.TransportDefault)]
    public async Task Send_ExhaustionRethrowsTheLastHandlerException(RetryExhaustionAction action)
    {
        var last = new IOException("last attempt");
        var recorder = new Recorder(new IOException(), last);
        await using var provider = Services(recorder, routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 1;
            options.InitialDelay = TimeSpan.Zero;
            options.OnExhaustion = action;
        })).BuildServiceProvider(validateScopes: true);

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));

        Assert.Same(last, thrown);
        recorder.Attempts.Should().HaveCount(2);
    }

    [Fact]
    public async Task Send_StopsAsSoonAsThePredicateDeclinesAFailure()
    {
        var permanent = new InvalidOperationException("invalid order");
        var recorder = new Recorder(new IOException(), permanent);
        await using var provider = Services(recorder, routes => routes.UseRecoverability(options =>
        {
            options.MaxRetries = 3;
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = exception => exception is IOException;
        })).BuildServiceProvider(validateScopes: true);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));

        Assert.Same(permanent, thrown);
        recorder.Attempts.Should().HaveCount(2);
    }

    [Fact]
    public async Task Send_ExplicitDeadLetterBypassesTheRetryPredicate()
    {
        var rejection = new DeadLetterMessageException("already withdrawn");
        var recorder = new Recorder(rejection);
        var classifications = 0;
        await using var provider = Services(recorder, routes => routes.UseRecoverability(options =>
        {
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = _ =>
            {
                classifications++;
                return true;
            };
        })).BuildServiceProvider(validateScopes: true);

        var thrown = await Assert.ThrowsAsync<DeadLetterMessageException>(() =>
            provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));

        Assert.Same(rejection, thrown);
        Assert.Single(recorder.Attempts);
        Assert.Equal(0, classifications);
    }

    [Fact]
    public async Task Publish_RestartsAllSubscribersInOrderAndSharesOneScopePerAttempt()
    {
        var recorder = new Recorder(new IOException());
        await using var provider = Services(recorder, routes => routes.UseRecoverability<Saved>(options =>
        {
            options.MaxRetries = 1;
            options.InitialDelay = TimeSpan.Zero;
        })).BuildServiceProvider(validateScopes: true);

        await provider.GetRequiredService<IEventRouter>().PublishAsync(new Saved());

        var calls = recorder.Attempts;
        Assert.Equal(new[] { typeof(Observer), typeof(Handler), typeof(Observer), typeof(Handler) },
            calls.Select(attempt => attempt.Handler.GetType()));
        Assert.Same(calls[0].Scope, calls[1].Scope);
        Assert.Same(calls[2].Scope, calls[3].Scope);
        Assert.NotSame(calls[0].Scope, calls[2].Scope);
        Assert.Single(calls.Select(attempt => attempt.MessageId).Distinct());
    }

    [Fact]
    public async Task Publish_DisabledOverrideSuppressesTheGlobalPolicyForThisEventOnly()
    {
        var failure = new IOException("notification failed");
        var recorder = new Recorder(failure);
        await using var provider = Services(recorder, routes =>
        {
            routes.UseRecoverability(options => options.InitialDelay = TimeSpan.Zero);
            routes.UseRecoverability<Saved>(options => options.Enabled = false);
        }).BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<IRoute66Router>();

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => router.PublishAsync(new Saved())));
        recorder.Attempts.Should().HaveCount(2);

        recorder.Failures.Enqueue(new IOException());
        await router.SendAsync(new Save());
        recorder.Attempts.Should().HaveCount(4);
    }

    [Fact]
    public async Task Query_ContractPolicyReturnsTheSuccessfulResultAndLeavesOtherContractsAlone()
    {
        var recorder = new Recorder(new IOException());
        await using var provider = Services(recorder, routes => routes.UseRecoverability<Read>(options =>
        {
            options.MaxRetries = 1;
            options.InitialDelay = TimeSpan.Zero;
        })).BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<IRoute66Router>();

        Assert.Equal(42, await router.QueryAsync<Read, int>(new Read()));
        recorder.Attempts.Should().HaveCount(2);
        Assert.NotSame(recorder.Attempts[0].Scope, recorder.Attempts[1].Scope);
        var commandFailure = new IOException("unrelated command");
        recorder.Failures.Enqueue(commandFailure);
        Assert.Same(commandFailure, await Assert.ThrowsAsync<IOException>(() => router.SendAsync(new Save())));
        recorder.Attempts.Should().HaveCount(3);
    }

    [Fact]
    public async Task AddRoute66_LastContractPolicyWinsIndependentlyOfTheGlobalPolicy()
    {
        var recorder = new Recorder(new IOException());
        var services = Services(recorder, routes => routes.UseRecoverability<Save>(options => options.MaxRetries = 0));
        services.AddRoute66(routes => routes.UseRecoverability<Save>(options =>
        {
            options.MaxRetries = 1;
            options.InitialDelay = TimeSpan.Zero;
        }));
        services.AddRoute66(routes => routes.UseRecoverability(options =>
        {
            options.InitialDelay = TimeSpan.Zero;
            options.ShouldRetry = _ => false;
        }));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var router = provider.GetRequiredService<IRoute66Router>();

        await router.SendAsync(new Save());
        recorder.Attempts.Should().HaveCount(2);
        var queryFailure = new IOException("no query retries");
        recorder.Failures.Enqueue(queryFailure);
        Assert.Same(queryFailure, await Assert.ThrowsAsync<IOException>(() => router.QueryAsync<Read, int>(new Read())));
        recorder.Attempts.Should().HaveCount(3);
    }

    [Fact]
    public async Task AddRoute66_ConfigurationReplacesAnEarlierGlobalPolicyAndAppliesToExistingRoutes()
    {
        var last = new IOException("no more retries");
        var recorder = new Recorder(new IOException(), last);
        var services = Services(recorder, routes => routes.UseRecoverability(options => options.MaxRetries = 0));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:Recoverability:MaxRetries"] = "1",
            ["Route66:Recoverability:InitialDelay"] = "00:00:00",
            ["Route66:Recoverability:OnExhaustion"] = "DeadLetter"
        }).Build();
        services.AddRoute66(configuration.GetSection("Route66"));
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            provider.GetRequiredService<IQueryRouter>().QueryAsync<Read, int>(new Read()));

        Assert.Same(last, thrown);
        recorder.Attempts.Should().HaveCount(2);
    }

    [Fact]
    public void AddRoute66_RejectsUnknownRecoverabilitySettingsDuringRegistration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Route66:Recoverability:MaxRetires"] = "1"
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddRoute66(configuration.GetSection("Route66")));

        Assert.Contains("Route66:Recoverability:MaxRetires", error.Message);
    }

    private static ServiceCollection Services(Recorder recorder, Action<Route66Builder>? configure = null)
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
