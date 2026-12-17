using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

// This assembly has no access to internals in Core or the registration package.
public class ExecutionPolicyTests
{
    [Theory]
    [InlineAutoData("handled")]
    [InlineAutoData("duplicate")]
    [InlineAutoData("linked")]
    [InlineAutoData("missing")]
    [InlineAutoData("twice")]
    [InlineAutoData("contradictory")]
    public void PoliciesOwnOneOrderedGroup(string behaviour, Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAPolicy(behaviour))
            .When(_ => scenario.WhenPublishingAsync(id))
            .Then(_ => scenario.ThenTheOutcomeAndOrderAreEnforced(behaviour))
            .And(_ => scenario.ThenTheAttemptCannotEscapeAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void IndependentCommandsBypassTheOrdinaryBoundary(Guid id)
    {
        var scenario = new Scenario();
        this.Given(_ => scenario.GivenAnIndependentCommand())
            .When(_ => scenario.WhenSendingAsync(id))
            .Then(_ => scenario.ThenOnlyTheHandlerRan())
            .BDDfy();
    }

    private sealed record Notice(Guid Id) : IEvent;
    private sealed record Start(Guid Id) : ICommand;

    private sealed class Independent(Scenario scenario) : ICommandHandler<Start>, IIndependentHandler
    {
        public Task HandleAsync(IMessageContext<Start> context, CancellationToken token) =>
            scenario.RecordHandlerAsync();
    }

    private sealed class Scenario : IHandlerExecutionPolicy, IEventHandler<Notice>, IDuplicateRecovery<Notice>
    {
        private readonly ServiceCollection _services = new();
        private readonly List<string> _trace = new();
        private CancellationToken _invocationToken;
        private string _behaviour = null!;
        private Func<Task> _late = null!;
        private Exception? _failure;
        private ExecutionContext? _escapedContext;

        public void GivenAnIndependentCommand()
        {
            _services.AddSingleton(this);
            _services.AddTransient<ICommandHandler<Start>, Independent>();
            _services.AddRoute66(r =>
            {
                r.UseDirect(d => d.Send<Start>());
                r.AddExecutionPolicy<Scenario>(Array.Empty<Type>(), deferCommandActivation: true);
            });
        }

        public async Task WhenSendingAsync(Guid id)
        {
            await using var provider = _services.BuildServiceProvider(true);
            await provider.GetRequiredService<ICommandRouter>().SendAsync(new Start(id));
        }

        public void ThenOnlyTheHandlerRan() => _trace.ShouldBe(new[] { "handler" });

        public void GivenAPolicy(string behaviour)
        {
            _behaviour = behaviour;
            _services.AddScoped(_ => this);
            _services.AddSingleton<IEventHandler<Notice>>(this);
            _services.AddSingleton<IEventHandler<Notice>>(this);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(d => d.Publish<Notice>());
                routes.AddExecutionPolicy<Scenario>(new[] { typeof(Notice) });
                routes.AddDuplicateRecovery<Notice, Recovery>();
            });
        }

        public async Task WhenPublishingAsync(Guid id)
        {
            await using var provider = _services.BuildServiceProvider(true);
            var router = provider.GetRequiredService<IEventRouter>();
            _failure = await Record.ExceptionAsync(() => router.PublishAsync(new Notice(id)));
        }

        public void ThenTheOutcomeAndOrderAreEnforced(string behaviour)
        {
            if (behaviour is "handled" or "duplicate" or "linked")
            {
                _failure.ShouldBeNull();
                _trace.ShouldBe(behaviour == "duplicate"
                    ? new[] { "begin", "recover" }
                    : new[] { "begin", "handler", "handler", "complete" });
            }
            else
            {
                _failure.ShouldBeOfType<InvalidOperationException>();
                _trace.Count(entry => entry == "handler").ShouldBe(behaviour == "missing" ? 0 : 2);
                _trace.ShouldNotContain("recover");
            }
        }

        public async Task ThenTheAttemptCannotEscapeAsync()
        {
            ExecutionContext.Run(_escapedContext!, _ => DeliveryInfo.Current.ShouldBeNull(), null);
            (await Record.ExceptionAsync(_late)).ShouldBeOfType<InvalidOperationException>();
        }

        public ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token) =>
            throw new NotSupportedException();

        public async Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token) where T : IMessage
        {
            _escapedContext = ExecutionContext.Capture();
            _trace.Add("begin");
            _late = () => attempt.InvokeAsync(token);
            if (_behaviour == "duplicate")
            {
                return ExecutionOutcome.Duplicate;
            }
            using var timeout = new CancellationTokenSource();
            _invocationToken = _behaviour == "linked" ? timeout.Token : token;
            if (_behaviour != "missing")
            {
                await attempt.InvokeAsync(_invocationToken);
            }
            if (_behaviour == "twice")
            {
                await attempt.InvokeAsync(token);
            }
            _trace.Add("complete");
            return _behaviour == "contradictory" ? ExecutionOutcome.Duplicate : ExecutionOutcome.Handled;
        }

        public Task HandleAsync(IMessageContext<Notice> context, CancellationToken token)
        {
            token.ShouldBe(_invocationToken);
            return RecordHandlerAsync();
        }

        public Task RecordHandlerAsync()
        {
            _trace.Add("handler");
            return Task.CompletedTask;
        }

        public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token)
        {
            _trace.Add("recover");
            return Task.CompletedTask;
        }
    }

    private sealed class Recovery(Scenario scenario) : IDuplicateRecovery<Notice>
    {
        public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token) => scenario.RecoverAsync(delivery, token);
    }
}
