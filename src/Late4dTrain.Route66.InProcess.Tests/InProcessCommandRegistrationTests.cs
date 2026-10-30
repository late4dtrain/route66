using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessCommandRegistrationTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsRegistered_ResolvesAndExecutesMatchingHandler(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsRegisteredForInProcess())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenOnlyCreateDinnerIsRegistered_DoesNotHandleCancelDinner(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateAndCancelHandlersAreInContainerButOnlyCreateIsRegistered())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingCancelDinnerShouldThrowRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsNotRegistered_ThrowsRouteNotFound(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsRegisteredForInProcess())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingCancelDinnerShouldThrowRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RegisterHandlersFor_WhenCalledTwiceForTheSameCommand_RoutesItOnce(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerIsRegisteredTwiceForInProcess())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenHandlerIsScoped_ResolvesItFromAScopePerDispatch(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsScopedAndScopesAreValidated())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenHandlerThrowsSynchronously_PropagatesTheOriginalException(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenRejectDinnerHandlerThrowsSynchronously())
            .When(_ => fixture.WhenSendingRejectDinnerCommand())
            .Then(_ => fixture.ThenSendingRejectDinnerShouldFailWithTheHandlersOwnException())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RegisterHandlersFor_WhenMultipleCommandHandlersAreRegistered_ThrowsExactlyOneRequired(InProcessCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleCreateDinnerHandlersAreRegisteredForInProcess())
            .When(_ => fixture.WhenConfiguringInProcessWithDuplicateCommandHandlers())
            .Then(_ => fixture.ThenConfigurationShouldFailWithMultipleCommandHandlerError())
            .BDDfy();
    }
}
