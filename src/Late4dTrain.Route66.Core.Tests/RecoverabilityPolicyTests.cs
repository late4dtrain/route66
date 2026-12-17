using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Core.Tests.Fixtures.RecoverabilityPolicyFixture;

namespace Late4dTrain.Route66.Core.Tests;

public class RecoverabilityPolicyTests
{
    [Theory]
    [InlineData(1, 0, 80)]
    [InlineData(1, 0.5, 100)]
    [InlineData(1, 1, 120)]
    [InlineData(2, 0.5, 200)]
    [InlineData(3, 0.5, 400)]
    [InlineData(4, 0.5, 800)]
    [InlineData(5, 0.5, 1600)]
    [InlineData(8, 0.5, 10000)]
    [InlineData(int.MaxValue, 0, 8000)]
    [InlineData(int.MaxValue, 1, 10000)]
    public void DefaultBackoffVariesAroundTheCappedExponentialDelay(int retry, double sample, int milliseconds)
    {
        var policy = new RecoverabilityPolicy(new RecoverabilityOptions());
        policy.MaxRetries.ShouldBe(3);
        policy.OnExhaustion.ShouldBe(RetryExhaustionAction.DeadLetter);
        policy.DelayFor(retry, sample).ShouldBe(TimeSpan.FromMilliseconds(milliseconds));
    }

    [Theory]
    [AutoData]
    public void ZeroDelayAndHugeMultipliersCannotOverflow(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenAnExtremeMultiplierWithZeroAndPositiveDelays())
            .When(_ => fixture.WhenCalculatingBoundaryDelays())
            .Then(_ => fixture.ThenZeroRemainsImmediate())
            .And(_ => fixture.AndThePositiveDelayStopsAtTheCap())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void JitterStaysWithinBoundsEvenAtTheMaximum(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenFiftyPercentJitterWithATwoSecondCap())
            .When(_ => fixture.WhenSamplingInitialAndCappedDelays())
            .Then(_ => fixture.ThenTheInitialSamplesStayWithinTheJitterRange())
            .And(_ => fixture.AndTheCappedSamplesNeverExceedTheMaximum())
            .BDDfy();
    }

    [Theory]
    [InlineData("MaxRetries", "-1")]
    [InlineData("InitialDelay", "-00:00:00.001")]
    [InlineData("MaxDelay", "00:00:00.050")]
    [InlineData("MaxDelay", "50.00:00:00")]
    [InlineData("BackoffMultiplier", "0.5")]
    [InlineData("BackoffMultiplier", "NaN")]
    [InlineData("BackoffMultiplier", "Infinity")]
    [InlineData("JitterRatio", "-0.01")]
    [InlineData("JitterRatio", "1.01")]
    [InlineData("JitterRatio", "NaN")]
    [InlineData("OnExhaustion", "42")]
    public void InvalidConfigurationFailsAtRegistration(string setting, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Recoverability:{setting}"] = value
        }).Build();

        var error = Record.Exception(() => new ServiceCollection().AddRoute66(config));
        error.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe(setting);
    }

    [Theory]
    [AutoData]
    public void InvalidContractOverrideFailsDuringRegistration(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenAnInfiniteJitterOverride())
            .When(_ => fixture.WhenRegisteringTheWorkPolicy())
            .Then(_ => fixture.ThenRegistrationRejectsTheJitterRatio())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ConfiguredBackoffUsesTheRegisteredClockAndStopsAtTheCap(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenFourFailuresAndAnOverriddenRetryLimit())
            .When(_ => fixture.WhenAdvancingTheClockThroughFourRetries())
            .Then(_ => fixture.ThenDispatchWaitedForTheConfiguredCappedDelays())
            .And(_ => fixture.AndTheHandlerWasCalled(5))
            .And(_ => fixture.AndEachRetryReportedTheContractAndFailure())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelDuringBackoffStopsBeforeTheNextAttempt(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenAHandlerThatKeepsFailing())
            .When(_ => fixture.WhenCancellingDuringTheFirstBackoff())
            .Then(_ => fixture.ThenTheDispatchWasCancelledDuringTheDefaultDelay())
            .And(_ => fixture.AndOneScheduledRetryWasLoggedWithoutAnAttempt())
            .And(_ => fixture.AndTheHandlerWasCalled(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ConcurrentDispatchesHaveIndependentRetryBudgets(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenEachDispatchHasOneRetry())
            .When(_ => fixture.WhenTwoDispatchesRetryInReverseOrder())
            .Then(_ => fixture.ThenEachDispatchWaitedForItsOwnFirstDelay())
            .And(_ => fixture.AndTheHandlerWasCalled(4))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ThrowingClassifierPreservesTheHandlerExceptionAndStops(RecoverabilityPolicyFixture fixture)
    {
        this.Given(_ => fixture.GivenAClassifierThatThrows())
            .When(_ => fixture.WhenDispatchingFailingWork())
            .Then(_ => fixture.ThenTheOriginalHandlerErrorEscapes())
            .And(_ => fixture.AndTheHandlerWasCalled(1))
            .And(_ => fixture.AndBothRecoveryFailuresWereLogged())
            .BDDfy();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailingDisposalNeverReplaysSuccessOrMasksPermanentRejection(bool reject)
    {
        var calls = new Handler();
        var services = new ServiceCollection();
        services.AddScoped<ICommandHandler<Work>>(_ => new FaultyScope(calls, reject));
        services.AddRoute66(routes => routes.UseRecoverability(options => options.InitialDelay = TimeSpan.Zero));
        await using var provider = services.BuildServiceProvider();

        var error = await Record.ExceptionAsync(() => Dispatch(provider));
        if (reject)
        {
            error.ShouldBeOfType<DeadLetterMessageException>();
        }
        else
        {
            error.ShouldBeOfType<IOException>();
        }

        calls.Calls.ShouldBe(1);
    }
}
