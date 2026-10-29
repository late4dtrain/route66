using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessQueryRegistrationFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private IQueryRouter? _queryRouter;
    private ServiceProvider? _serviceProvider;
    private GetDinner? _query;
    private DinnerDetails? _queryResult;
    private DinnerDetails? _foundDinner;
    private Func<Task>? _queryAction;
    private Action? _configureAction;

    public void GivenGetDinnerHandlerIsRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<QueryInvocationRecorder>();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<GetDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenOnlyGetDinnerIsRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<GetDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenFindDinnerHandlerFindsNoDinnerForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<FindDinner, DinnerDetails?>, FindDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<FindDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenMultipleGetDinnerHandlersAreRegisteredForInProcess()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerSecondHandler>();

        _configureAction = () =>
            _services.AddRoute66(route66Options =>
            {
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFor<GetDinner>();
                });
            });
    }

    public void WhenQueryingDinner()
    {
        _query = new GetDinner(Guid.NewGuid());
        _queryResult = _queryRouter!.QueryAsync<GetDinner, DinnerDetails>(_query).GetAwaiter().GetResult();
    }

    public void WhenQueryingDinnerStatus()
    {
        _queryAction = async () =>
            await _queryRouter!.QueryAsync<GetDinnerStatus, DinnerStatus>(new GetDinnerStatus(Guid.NewGuid()));
    }

    public void WhenFindingDinner()
    {
        _queryAction = async () =>
            _foundDinner = await _queryRouter!.QueryAsync<FindDinner, DinnerDetails?>(new FindDinner(Guid.NewGuid()));
    }

    public void WhenConfiguringInProcessWithDuplicateQueryHandlers()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenQueryResultAndInvokedHandlerShouldMatchExpectedData()
    {
        _queryResult.Should().NotBeNull();
        _query.Should().NotBeNull();

        _queryResult!.DinnerId.Should().Be(_query!.DinnerId);
        _queryResult.Source.Should().Be("in-process");

        var recorder = _serviceProvider!.GetRequiredService<QueryInvocationRecorder>();
        recorder.WasInvoked.Should().BeTrue();
        recorder.LastQuery.Should().BeSameAs(_query);
        recorder.LastDinnerId.Should().Be(_query.DinnerId);
    }

    public void ThenQueryShouldFailWithRouteNotFound()
    {
        _queryAction.Should().NotBeNull();

        _queryAction!
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for query type*")
            .GetAwaiter()
            .GetResult();
    }

    public void ThenTheQueryShouldReturnNoDinner()
    {
        _queryAction.Should().NotBeNull();

        _queryAction!
            .Should()
            .NotThrowAsync()
            .GetAwaiter()
            .GetResult();

        _foundDinner.Should().BeNull();
    }

    public void ThenConfigurationShouldFailWithMultipleQueryHandlerError()
    {
        _configureAction.Should().NotBeNull();

        _configureAction!
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("Multiple query handlers registered for query type*");
    }

    public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerDetails>
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record GetDinnerStatus(Guid DinnerId) : IQuery<DinnerStatus>
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record FindDinner(Guid DinnerId) : IQuery<DinnerDetails?>
    {
        public Guid CorrelationId { get; set; } = Guid.NewGuid();
    }

    public sealed record DinnerDetails(Guid DinnerId, string Source);
    public sealed record DinnerStatus(Guid DinnerId, string Status);

    public sealed class QueryInvocationRecorder
    {
        public bool WasInvoked { get; private set; }
        public Guid? LastDinnerId { get; private set; }
        public GetDinner? LastQuery { get; private set; }

        public void Record(GetDinner query)
        {
            WasInvoked = true;
            LastDinnerId = query.DinnerId;
            LastQuery = query;
        }
    }

    public sealed class GetDinnerHandler : IQueryHandler<GetDinner, DinnerDetails>
    {
        private readonly QueryInvocationRecorder _recorder;

        public GetDinnerHandler(QueryInvocationRecorder recorder)
        {
            _recorder = recorder;
        }

        public Task<DinnerDetails> HandleAsync(GetDinner query, CancellationToken cancellationToken = default)
        {
            _recorder.Record(query);
            return Task.FromResult(new DinnerDetails(query.DinnerId, "in-process"));
        }
    }

    public sealed class GetDinnerSecondHandler : IQueryHandler<GetDinner, DinnerDetails>
    {
        public Task<DinnerDetails> HandleAsync(GetDinner query, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new DinnerDetails(query.DinnerId, "second-handler"));
        }
    }

    public sealed class FindDinnerHandler : IQueryHandler<FindDinner, DinnerDetails?>
    {
        public Task<DinnerDetails?> HandleAsync(FindDinner query, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<DinnerDetails?>(null);
        }
    }
}
