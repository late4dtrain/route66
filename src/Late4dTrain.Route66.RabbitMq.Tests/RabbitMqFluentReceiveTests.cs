using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqFluentReceiveTests
{
    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void RequiredEventsCheckTheFinalProviderBeforeStarting(bool configured, bool manual,
        RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenARequiredEvent(queue, configured))
            .When(_ => fixture.WhenStartingWithoutAnUnkeyedHandler(manual))
            .Then(_ => fixture.ThenStartupShouldFailBeforeOpeningTheFirstConsumer())
            .And(_ => fixture.AndALateFactoryCanPassPreflightWithoutBeingCalled())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("incomplete")]
    [InlineAutoData("command")]
    [InlineAutoData("query")]
    [InlineAutoData("conflict")]
    public void RejectsInvalidRequirements(string invalid, RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenDeclaringInvalidRequirement(invalid))
            .Then(_ => fixture.ThenTheRequirementShouldBeRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void Receive_SelectingASourceAfterTheCallbackCannotRegisterAHandler(bool configured, RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenUsingARetainedBuilder(configured, false))
            .Then(_ => fixture.ThenTheIncompleteDeclarationIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void Receive_ARetainedBuilderCannotAddAnotherReceiver(bool configured, RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenUsingARetainedBuilder(configured, true))
            .Then(_ => fixture.ThenOneReceiverAndHandlerAreRegistered())
            .BDDfy();
    }

    internal const string ConnectionString = "amqp://guest:guest@localhost:5672/";

    [Theory]
    [AutoData]
    public void Receive_RegistersTransientHandlersAndPreservesQueueBinding(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenRegisteringHandlersAndBindingTheEventQueue())
            .Then(_ => fixture.ThenAllThreeHandlersShouldBeTransient())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_RepeatedPairAcrossAddRoute66CallsAddsOneService(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnEventReceiver(queue))
            .When(_ => fixture.WhenDeclaringTheSameHandlerOnAnotherQueue())
            .Then(_ => fixture.ThenThereShouldBeOneTransientEventHandler())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_SplittingAQueueAcrossAddRoute66CallsFailsAtRegistration(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderReceiver(queue))
            .When(_ => fixture.WhenReceivingAnotherTypeFromTheSameQueue())
            .Then(_ => fixture.ThenRegistrationShouldNameTheDuplicateQueue())
            .And(_ => fixture.ThenTheFailureShouldOmitConnectionDetails())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_ChangingCredentialsOrSpellingTheDefaultVirtualHostDoesNotCreateAnotherQueue(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderReceiver(queue))
            .When(_ => fixture.WhenReceivingUsingTheExplicitDefaultVirtualHostWithoutCredentials())
            .Then(_ => fixture.ThenRegistrationShouldRequireOneRabbitMqCall())
            .And(_ => fixture.ThenTheFailureShouldOmitConnectionDetails())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_GroupsTypesWithinOneCallAndAllowsTheSameQueueOnAnotherBroker(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenGroupingOrdersAndReusingTheQueueOnAnotherBroker())
            .Then(_ => fixture.ThenTheReceiveLoopCountShouldBe(2))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_KeepsVirtualHostsPortsAndCaseSensitiveQueueNamesSeparate(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenVaryingQueueCaseVirtualHostAndPort())
            .Then(_ => fixture.ThenTheReceiveLoopCountShouldBe(4))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_InvalidConnectionIsStillValidatedWhenResolvingTheLoop(RabbitMqFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAReceiverWithAnInvalidConnection(queue))
            .When(_ => fixture.WhenResolvingTheReceiveLoop())
            .Then(_ => fixture.ThenResolutionShouldFailWithAUriFormatError())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_UnfinishedHandlerDeclarationFails(RabbitMqFluentReceiveFixture fixture, Guid brokerId)
    {
        this.Given(_ => fixture.GivenABroker(brokerId))
            .When(_ => fixture.WhenDeclaringAnOrderHandlerWithoutASource())
            .Then(_ => fixture.ThenRegistrationShouldRequireASource())
            .BDDfy();
    }

    public sealed record PlaceOrder : ICommand;
    public sealed record FindOrder : IQuery<int>;
    public sealed record OrderPlaced : IEvent;

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class FindOrderHandler : IQueryHandler<FindOrder, int>
    {
        public Task<int> HandleAsync(IQueryContext<FindOrder> context, CancellationToken cancellationToken = default) => Task.FromResult(1);
    }

    public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
    {
        public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
