using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Direct.Tests.Fixtures.DirectRecoverabilityFixture;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectRecoverabilityTests
{
    [Theory]
    [AutoData]
    public void Send_WithoutRecoverability_PropagatesTheFirstFailure(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAFailingSaveWithoutRecoverability())
            .When(_ => fixture.WhenSendingAFailingSave())
            .Then(_ => fixture.ThenTheOriginalFailureEscapes())
            .And(_ => fixture.AndTheAttemptCountIs(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_RetriesInFreshScopesWithTheSameMessageAndConversation(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoTransientSaveFailures())
            .When(_ => fixture.WhenSavingInAParentConversation())
            .Then(_ => fixture.ThenThreeFreshScopesWereDisposed())
            .And(_ => fixture.AndAllAttemptsKeptTheMessageAndConversation())
            .BDDfy();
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

        var thrown = await Should.ThrowAsync<IOException>(() =>
            provider.GetRequiredService<ICommandRouter>().SendAsync(new Save()));

        thrown.ShouldBeSameAs(last);
        recorder.Attempts.Count.ShouldBe(2);
    }

    [Theory]
    [AutoData]
    public void Send_StopsAsSoonAsThePredicateDeclinesAFailure(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenATransientThenAPermanentFailure())
            .When(_ => fixture.WhenSendingAFailingSave())
            .Then(_ => fixture.ThenTheOriginalFailureEscapes())
            .And(_ => fixture.AndTheAttemptCountIs(2))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_ExplicitDeadLetterBypassesTheRetryPredicate(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAnExplicitRejectionAndAnAcceptingPredicate())
            .When(_ => fixture.WhenSendingAFailingSave())
            .Then(_ => fixture.ThenTheOriginalFailureEscapes())
            .And(_ => fixture.AndTheAttemptCountIs(1))
            .And(_ => fixture.AndThePredicateWasNeverCalled())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Publish_RestartsAllSubscribersInOrderAndSharesOneScopePerAttempt(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenOneRetryForAFailingSubscriber())
            .When(_ => fixture.WhenPublishingSaved())
            .Then(_ => fixture.ThenBothSubscribersRanInOrderOnEachAttempt())
            .And(_ => fixture.AndOnlySubscribersInTheSameAttemptSharedAScope())
            .And(_ => fixture.AndAllAttemptsUsedTheSameMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Publish_DisabledOverrideSuppressesTheGlobalPolicyForThisEventOnly(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenRetriesAreDisabledOnlyForSaved())
            .When(_ => fixture.WhenPublishingThenSaving())
            .Then(_ => fixture.ThenTheOriginalFailureEscapes())
            .And(_ => fixture.AndOnlyTheCommandWasRetried())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_ContractPolicyReturnsTheSuccessfulResultAndLeavesOtherContractsAlone(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenOneRetryOnlyForRead())
            .When(_ => fixture.WhenQueryingThenSaving())
            .Then(_ => fixture.ThenTheQuerySucceededInAFreshScope())
            .And(_ => fixture.AndTheNextDispatchFailedWithoutRetry())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_LastContractPolicyWinsIndependentlyOfTheGlobalPolicy(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAReplacementSavePolicyAndANonRetryingDefault())
            .When(_ => fixture.WhenSavingThenQuerying())
            .Then(_ => fixture.ThenTheCommandSucceededOnItsRetry())
            .And(_ => fixture.AndTheNextDispatchFailedWithoutRetry())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_ConfigurationReplacesAnEarlierGlobalPolicyAndAppliesToExistingRoutes(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenConfigurationOverridesAnExistingPolicy())
            .When(_ => fixture.WhenRunningAFailingQuery())
            .Then(_ => fixture.ThenTheOriginalFailureEscapes())
            .And(_ => fixture.AndTheAttemptCountIs(2))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_RejectsUnknownRecoverabilitySettingsDuringRegistration(DirectRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAMisspelledRetrySetting())
            .When(_ => fixture.WhenRegisteringTheConfiguration())
            .Then(_ => fixture.ThenTheErrorNamesTheUnknownSetting())
            .BDDfy();
    }
}
