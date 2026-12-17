using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.Recoverability;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Core.Tests.Fixtures.ReceivedMessageRecoverabilityFixture;

namespace Late4dTrain.Route66.Core.Tests;

public class ReceivedMessageRecoverabilityTests
{
    [Theory]
    [AutoData]
    public void BrokenClassifierRejectsOnceWithOriginalQueryFailure(ReceivedMessageRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAnOfflineQueryAndABrokenClassifier())
            .When(_ => fixture.WhenReceivingTheQuery())
            .Then(_ => fixture.ThenTheQueryIsRejectedWithItsOriginalFailure())
            .And(_ => fixture.AndFreshAttemptsWereDisposed(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ZeroRetriesStillAppliesExhaustionOnTheFirstFailure(ReceivedMessageRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenACommandWithNoRetries())
            .When(_ => fixture.WhenReceivingTheCommand())
            .Then(_ => fixture.ThenTheCommandIsRejectedWithoutRememberingIt())
            .And(_ => fixture.AndFreshAttemptsWereDisposed(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_AnswersAfterTwoRetriesInFreshScopesWithoutUsingTheDuplicateStore(ReceivedMessageRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryThatFailsTwice())
            .When(_ => fixture.WhenReceivingTheQuery())
            .Then(_ => fixture.ThenTheQueryReturnsItsCorrelatedAnswer())
            .And(_ => fixture.AndTheQueryBypassedDuplicateDetection())
            .And(_ => fixture.AndFreshAttemptsWereDisposed(3))
            .BDDfy();
    }

    [Theory]
    [InlineData(RetryExhaustionAction.DeadLetter, false)]
    [InlineData(RetryExhaustionAction.TransportDefault, true)]
    public async Task Query_OnExhaustion_AnswersWithTheOriginalHandlerErrorAndAppliesSettlement(
        RetryExhaustionAction action, bool handled)
    {
        await using var app = new Receiver(attempt => new IOException($"Failure {attempt}"), action);

        var result = await app.ReceiveAsync("status");

        result.IsHandled.ShouldBe(handled);
        result.RejectionReason.ShouldBe(handled ? null : "Failure 3");
        AssertFailedAnswer(result, typeof(IOException).FullName!, "Failure 3");
        app.Operations.ShouldBe(new[] { "read", "handle", "handle", "handle" });
        app.AssertAttempts(3);
    }

    [Theory]
    [AutoData]
    public void Query_OutsideTheRetryPredicate_IsRejectedImmediatelyWithItsOriginalError(ReceivedMessageRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueryOutsideTheRetryPredicate())
            .When(_ => fixture.WhenReceivingTheQuery())
            .Then(_ => fixture.ThenTheQueryIsRejectedWithItsOriginalFailure())
            .And(_ => fixture.AndFreshAttemptsWereDisposed(1))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Query_ExplicitlyDeadLettered_IsNeverRetriedEvenWhenThePredicateAcceptsEverything(ReceivedMessageRecoverabilityFixture fixture)
    {
        this.Given(_ => fixture.GivenARejectionDespiteAnAcceptingRetryPredicate())
            .When(_ => fixture.WhenReceivingTheQuery())
            .Then(_ => fixture.ThenTheQueryIsRejectedWithItsOriginalFailure())
            .And(_ => fixture.AndFreshAttemptsWereDisposed(1))
            .BDDfy();
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task SuccessfulRetry_RemembersTheDeliveryOnceAfterSuccessAndSkipsRedelivery(string type)
    {
        await using var app = new Receiver(attempt => attempt < 3 ? new IOException() : null);

        var result = await app.ReceiveAsync(type);
        var redelivery = await app.ReceiveAsync(type);

        result.IsHandled.ShouldBeTrue();
        redelivery.IsHandled.ShouldBeTrue();
        app.Operations.ShouldBe(new[] { "lookup", "read", "handle", "handle", "handle", "remember", "lookup" });
        app.AssertAttempts(3);
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task ExhaustedRetries_RejectWithoutRememberingTheFailedDelivery(string type)
    {
        await using var app = new Receiver(attempt => attempt <= 3 ? new IOException("Out of stock") : null);

        var result = await app.ReceiveAsync(type);

        result.RejectionReason.ShouldBe("Out of stock");
        result.Answer.ShouldBeNull();
        app.Operations.ShouldBe(new[] { "lookup", "read", "handle", "handle", "handle" });
        (await app.ReceiveAsync(type)).IsHandled.ShouldBeTrue();
        app.AssertAttempts(4);
        app.Operations.Last().ShouldBe("remember");
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    public async Task TransportDefault_PropagatesTheLastFailureForRedeliveryWithoutRememberingIt(string type)
    {
        await using var app = new Receiver(attempt => new IOException($"Failure {attempt}"),
            RetryExhaustionAction.TransportDefault);

        var failure = await Record.ExceptionAsync(() => app.ReceiveAsync(type));

        failure.ShouldBeOfType<IOException>().Message.ShouldBe("Failure 3");
        app.Operations.ShouldBe(new[] { "lookup", "read", "handle", "handle", "handle" });
        app.AssertAttempts(3);
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    [InlineData("status")]
    public async Task MalformedJson_IsRejectedAfterOneReadWithoutInvokingAHandler(string type)
    {
        await using var app = new Receiver(_ => null);

        var result = await app.ReceiveAsync(type, body: "{");

        result.IsHandled.ShouldBeFalse();
        app.Operations.ShouldBe(type == "status" ? new[] { "read" } : new[] { "lookup", "read" });
        if (type == "status")
        {
            AssertFailedAnswer(result, QueryAnswers.RejectedErrorType, result.RejectionReason!);
        }
    }

    [Theory]
    [InlineData("place")]
    [InlineData("placed")]
    [InlineData("status")]
    public async Task CancellationDuringHandling_EscapesWithoutRetryingOrRememberingTheMessage(string type)
    {
        using var stopping = new CancellationTokenSource();
        await using var app = new Receiver(_ =>
        {
            stopping.Cancel();
            return new OperationCanceledException(stopping.Token);
        });

        var cancellation = await Record.ExceptionAsync(() => app.ReceiveAsync(type, token: stopping.Token));
        cancellation.ShouldBeAssignableTo<OperationCanceledException>();

        app.AssertAttempts(1);
        app.Operations.ShouldNotContain("remember");
    }
}
