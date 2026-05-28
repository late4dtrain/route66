using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessQueryRegistrationTests
{
    [Fact]
    public async Task QueryAsync_WhenQueryIsRegistered_ResolvesHandlerReturnsResultAndPassesQueryInstance()
    {
        var services = new ServiceCollection();
        services.AddSingleton<QueryInvocationRecorder>();
        services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<GetDinner>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();

        var dinnerId = Guid.NewGuid();
        var query = new GetDinner(dinnerId);

        var result = await queryRouter.QueryAsync<GetDinner, DinnerDetails>(query);

        result.DinnerId.Should().Be(dinnerId);
        result.Source.Should().Be("in-process");

        var recorder = serviceProvider.GetRequiredService<QueryInvocationRecorder>();
        recorder.WasInvoked.Should().BeTrue();
        recorder.LastQuery.Should().BeSameAs(query);
        recorder.LastDinnerId.Should().Be(dinnerId);
    }

    [Fact]
    public async Task QueryAsync_WhenQueryIsNotRegistered_ThrowsRouteNotFound()
    {
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();

        services.AddRoute66(route66Options =>
        {
            route66Options.UseInProcess(inProcessOptions =>
            {
                inProcessOptions.RegisterHandlersFor<GetDinner>();
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        var queryRouter = serviceProvider.GetRequiredService<IQueryRouter>();

        Func<Task> act = async () =>
            await queryRouter.QueryAsync<GetDinnerStatus, DinnerStatus>(new GetDinnerStatus(Guid.NewGuid()));

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("No route found for query type*");
    }

    [Fact]
    public void RegisterHandlersFor_WhenMultipleQueryHandlersAreRegistered_ThrowsExactlyOneRequired()
    {
        var services = new ServiceCollection();
        services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerHandler>();
        services.AddTransient<IQueryHandler<GetDinner, DinnerDetails>, GetDinnerSecondHandler>();

        Action act = () =>
            services.AddRoute66(route66Options =>
            {
                route66Options.UseInProcess(inProcessOptions =>
                {
                    inProcessOptions.RegisterHandlersFor<GetDinner>();
                });
            });

        act.Should()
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
}
