using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Direct.Tests.Fixtures;

public class DirectQueryRegistrationFixture
{
    private IServiceCollection _services = new ServiceCollection();
    private IQueryRouter? _queryRouter;
    private ServiceProvider? _serviceProvider;
    private GetDinner? _query;
    private DinnerDetails? _queryResult;
    private DinnerDetails? _foundDinner;
    private Func<Task>? _queryAction;
    private Action? _configureAction;

    public void GivenGetDinnerHandlerIsRegisteredForDirect()
    {
        _services = new ServiceCollection();
        _services.AddSingleton<QueryInvocationRecorder>();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Query<GetDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenOnlyGetDinnerIsRegisteredForDirect()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Query<GetDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenFindDinnerHandlerFindsNoDinnerForDirect()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<FindDinner, DinnerDetails?>, FindDinnerHandler>();

        _services.AddRoute66(route66Options =>
        {
            route66Options.UseDirect(directOptions =>
            {
                directOptions.Query<FindDinner>();
            });
        });

        _serviceProvider = _services.BuildServiceProvider();
        _queryRouter = _serviceProvider.GetRequiredService<IQueryRouter>();
    }

    public void GivenMultipleGetDinnerHandlersAreRegisteredForDirect()
    {
        _services = new ServiceCollection();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();
        _services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerSecondHandler>();

        _configureAction = () =>
            _services.AddRoute66(route66Options =>
            {
                route66Options.UseDirect(directOptions =>
                {
                    directOptions.Query<GetDinner>();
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

    public void WhenConfiguringDirectWithDuplicateQueryHandlers()
    {
        // Intentionally empty. Assertion is in Then.
    }

    public void ThenQueryResultAndInvokedHandlerShouldMatchExpectedData()
    {
        _queryResult.ShouldNotBeNull();
        _query.ShouldNotBeNull();

        _queryResult!.DinnerId.ShouldBe(_query!.DinnerId);
        _queryResult.Source.ShouldBe("direct");

        var recorder = _serviceProvider!.GetRequiredService<QueryInvocationRecorder>();
        recorder.WasInvoked.ShouldBeTrue();
        recorder.LastQuery.ShouldBeSameAs(_query);
        recorder.LastDinnerId.ShouldBe(_query.DinnerId);
    }

    public void ThenQueryShouldFailWithRouteNotFound()
    {
        _queryAction.ShouldNotBeNull();

        _queryAction!
            .ShouldThrowAsync<InvalidOperationException>().GetAwaiter().GetResult().Message.ShouldStartWith("No route found for query type");
    }

    public void ThenTheQueryShouldReturnNoDinner()
    {
        _queryAction.ShouldNotBeNull();

        _queryAction!
            .ShouldNotThrowAsync()
            .GetAwaiter()
            .GetResult();

        _foundDinner.ShouldBeNull();
    }

    public void ThenConfigurationShouldFailWithMultipleQueryHandlerError()
    {
        _configureAction.ShouldNotBeNull();

        _configureAction!
            .ShouldThrow<InvalidOperationException>().Message.ShouldStartWith("Multiple query handlers registered for query type");
    }

    public sealed record GetDinner(Guid DinnerId) : IQuery<DinnerDetails>;

    public sealed record GetDinnerStatus(Guid DinnerId) : IQuery<DinnerStatus>;

    public sealed record FindDinner(Guid DinnerId) : IQuery<DinnerDetails?>;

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

        public Task<DinnerDetails> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            _recorder.Record(context.Query);
            return Task.FromResult(new DinnerDetails(context.Query.DinnerId, "direct"));
        }
    }

    public sealed class GetDinnerSecondHandler : IQueryHandler<GetDinner, DinnerDetails>
    {
        public Task<DinnerDetails> HandleAsync(IQueryContext<GetDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new DinnerDetails(context.Query.DinnerId, "second-handler"));
        }
    }

    public sealed class FindDinnerHandler : IQueryHandler<FindDinner, DinnerDetails?>
    {
        public Task<DinnerDetails?> HandleAsync(IQueryContext<FindDinner> context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<DinnerDetails?>(null);
        }
    }
}
