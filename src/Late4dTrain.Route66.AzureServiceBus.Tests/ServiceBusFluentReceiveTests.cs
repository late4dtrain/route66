using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusFluentReceiveTests
{
    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void RequiredEventsCheckTheFinalProviderBeforeStarting(bool configured, bool manual,
        ServiceBusFluentReceiveFixture fixture, string queue)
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
    public void RejectsInvalidRequirements(string invalid, ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenDeclaringInvalidRequirement(invalid))
            .Then(_ => fixture.ThenTheRequirementShouldBeRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void Receive_SelectingASourceAfterTheCallbackCannotRegisterAHandler(bool configured, ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenUsingARetainedBuilder(configured, false))
            .Then(_ => fixture.ThenTheIncompleteDeclarationIsRejected())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void Receive_ARetainedBuilderCannotAddAnotherReceiver(bool configured, ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenUsingARetainedBuilder(configured, true))
            .Then(_ => fixture.ThenOneReceiverAndHandlerAreRegistered())
            .BDDfy();
    }

    internal const string ConnectionString =
        "Endpoint=sb://route66-tests.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=cm91dGU2Ng==";

    [Theory]
    [AutoData]
    public void Receive_RegistersTransientCommandQueryAndEventHandlers(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .When(_ => fixture.WhenRegisteringCommandQueryAndEventHandlers())
            .Then(_ => fixture.ThenAllThreeHandlersShouldBeTransient())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_RegisteredBeforeConfiguredRouteLookupNamesTheMessage(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenASendRouteForTheConfiguredOrderName(queue))
            .When(_ => fixture.WhenDeclaringTheOrderReceiverAlongsideConfiguration())
            .Then(_ => fixture.ThenTheOrderCommandHandlerShouldBeTransient())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_SecondCommandImplementationStillFails(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderQueue(queue))
            .And(_ => fixture.GivenAnotherOrderHandlerIsRegistered())
            .When(_ => fixture.WhenRegisteringTheOrderReceiver())
            .Then(_ => fixture.ThenRegistrationShouldRejectMultipleCommandHandlers())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_SplittingAQueueAcrossAddRoute66CallsFailsAtRegistration(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderReceiver(queue))
            .When(_ => fixture.WhenReceivingAnotherTypeFromTheUppercaseQueueName())
            .Then(_ => fixture.ThenRegistrationShouldNameTheDuplicateQueue())
            .And(_ => fixture.ThenTheFailureShouldOmitTheConnectionString())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_ChangingConnectionParametersDoesNotCreateAnotherQueue(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAnOrderReceiver(queue))
            .When(_ => fixture.WhenReceivingFromTheSameNamespaceWithAnEntityPath())
            .Then(_ => fixture.ThenRegistrationShouldRequireOneServiceBusCall())
            .And(_ => fixture.ThenTheFailureShouldOmitTheConnectionString())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_UsesTheEffectivePortForEmulatorEndpoints(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenReceiversOnTheDefaultAndAlternateEmulatorPorts(queue))
            .When(_ => fixture.WhenRegisteringTheExplicitDefaultPort())
            .Then(_ => fixture.ThenRegistrationShouldRequireOneServiceBusCall())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_InvalidConnectionIsStillValidatedWhenResolvingTheLoop(ServiceBusFluentReceiveFixture fixture, string queue)
    {
        this.Given(_ => fixture.GivenAReceiverWithAnInvalidConnection(queue))
            .When(_ => fixture.WhenResolvingTheReceiveLoop())
            .Then(_ => fixture.ThenResolutionShouldFailWithAFormatError())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_SplittingASubscriptionAcrossCallsFailsAtRegistration(ServiceBusFluentReceiveFixture fixture, Guid id)
    {
        this.Given(_ => fixture.GivenAnOrderSubscription(id))
            .When(_ => fixture.WhenSplittingTheSubscriptionAcrossServiceBusCalls())
            .Then(_ => fixture.ThenRegistrationShouldNameTheTopicAndSubscription())
            .And(_ => fixture.ThenTheFailureShouldOmitTheConnectionString())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_GroupsTypesWithinOneCallAndKeepsSubscriptionsAndNamespacesSeparate(ServiceBusFluentReceiveFixture fixture, Guid id)
    {
        this.Given(_ => fixture.GivenAnOrderSubscription(id))
            .When(_ => fixture.WhenGroupingOrderEventsAcrossSubscriptionsAndNamespaces())
            .Then(_ => fixture.ThenThereShouldBeThreeReceiveLoops())
            .BDDfy();
    }

    public sealed record PlaceOrder : ICommand;
    public sealed record FindOrder : IQuery<int>;
    public sealed record OrderPlaced : IEvent;
    public sealed record OrderCancelled : IEvent;

    public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
    {
        public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public sealed class OtherPlaceOrderHandler : ICommandHandler<PlaceOrder>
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
