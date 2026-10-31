using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectCommandRegistrationTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsRegistered_ResolvesAndExecutesMatchingHandler(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsRegisteredForDirect())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenOnlyCreateDinnerIsRegistered_DoesNotHandleCancelDinner(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateAndCancelHandlersAreInContainerButOnlyCreateIsRegistered())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingCancelDinnerShouldThrowRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsNotRegistered_ThrowsRouteNotFound(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsRegisteredForDirect())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingCancelDinnerShouldThrowRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenCalledTwiceForTheSameCommand_RoutesItOnce(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerIsRegisteredTwiceForDirect())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenHandlerIsScoped_ResolvesItFromAScopePerDispatch(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenCreateDinnerHandlerIsScopedAndScopesAreValidated())
            .When(_ => fixture.WhenSendingCreateDinnerCommand())
            .Then(_ => fixture.ThenCreateDinnerHandlerShouldBeInvokedWithExpectedCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenHandlerThrowsSynchronously_PropagatesTheOriginalException(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenRejectDinnerHandlerThrowsSynchronously())
            .When(_ => fixture.WhenSendingRejectDinnerCommand())
            .Then(_ => fixture.ThenSendingRejectDinnerShouldFailWithTheHandlersOwnException())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenMultipleCommandHandlersAreRegistered_ThrowsExactlyOneRequired(DirectCommandRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleCreateDinnerHandlersAreRegisteredForDirect())
            .When(_ => fixture.WhenConfiguringDirectWithDuplicateCommandHandlers())
            .Then(_ => fixture.ThenConfigurationShouldFailWithMultipleCommandHandlerError())
            .BDDfy();
    }
}
