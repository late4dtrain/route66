using AutoFixture.Xunit2;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusEntityCreationTests
{
    [Theory]
    [AutoData]
    public void EnsureCreated_InAnEmptyNamespace_CreatesEveryQueueTopicAndSubscriptionTheRoutesUse(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenEveryQueueSentToOrReceivedFromShouldBeCreated())
            .And(_ => fixture.ThenEveryTopicPublishedToOrReceivedFromShouldBeCreated())
            .And(_ => fixture.ThenEachSubscriptionShouldSelectOnlyTheTypesReceivedFromIt())
            .And(_ => fixture.ThenTheAdministrationClientShouldUseTheConnectionString())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenEverythingExists_LeavesItAlone(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .And(_ => fixture.GivenItsQueuesTopicsAndSubscriptionsAlreadyExist())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenNothingShouldBeCreated())
            .And(_ => fixture.ThenTheDefaultRulesShouldBeKept())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenASubscriptionItCreatedIsMissingAReceivedType_AddsARuleForIt(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .And(_ => fixture.GivenItsQueuesTopicsAndSubscriptionsAlreadyExist())
            .And(_ => fixture.GivenTheKitchenSubscriptionWasCreatedWhenOnlyDinnerIsReadyWasReceived())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenOnlyARuleForDinnerCancelledShouldBeAdded())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenASubscriptionHasARuleOfItsOwn_LeavesItsRulesAlone(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .And(_ => fixture.GivenItsQueuesTopicsAndSubscriptionsAlreadyExist())
            .And(_ => fixture.GivenTheKitchenSubscriptionHasARuleOfItsOwn())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenNothingShouldBeCreated())
            .And(_ => fixture.ThenTheKitchenSubscriptionShouldKeepOnlyItsOwnRule())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_WhenAnotherInstanceCreatesTheSameEntitiesMeanwhile_DoesNotFail(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .And(_ => fixture.GivenAnotherInstanceCreatesEverythingMeanwhile())
            .When(_ => fixture.WhenTheApplicationStarts())
            .Then(_ => fixture.ThenNothingShouldBeCreated())
            .BDDfy();
    }

    [Theory]
    [InlineData("orders/ready", "orders_ready-f6d3f354")]
    [InlineData("orders_ready-f6d3f354", "orders/ready")]
    public async Task NewSubscription_CollidingRuleNamesSelectBothTypesAndRemainStableOnRestart(string first, string second)
    {
        var client = new InMemoryServiceBusAdministrationClient();
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);
        Assert.Equal(ServiceBusEntityCreator.GetRuleName(first), ServiceBusEntityCreator.GetRuleName(second));

        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { first, second });
        var rules = client.Subscriptions[("orders", "board")];
        Assert.Equal(2, rules.Count);
        Assert.Equal(first, SelectedType(rules[0]));
        Assert.Equal(second, SelectedType(rules[1]));
        Assert.NotEqual(rules[0].Name, rules[1].Name);
        Assert.InRange(rules[1].Name.Length, 1, 50);

        client.Created.Clear();
        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { second, first });
        Assert.Empty(client.Created);
        Assert.Equal(2, rules.Count);
    }

    [Theory]
    [AutoData]
    public void ExistingSubscription_AddsTheOtherTypeWithoutReplacingACollidingRule(ServiceBusEntityRaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnExistingRuleFor("orders/ready"))
            .When(_ => fixture.WhenAddingTheCollidingType("orders_ready-f6d3f354"))
            .Then(_ => fixture.ThenTheSubscriptionShouldSelect("orders/ready", "orders_ready-f6d3f354"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ExistingSubscription_AcceptsAnEquivalentRuleCreatedConcurrently(ServiceBusEntityRaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnExistingRuleFor("accepted"))
            .And(_ => fixture.GivenAnotherInstanceAddsAnEquivalentRule())
            .When(_ => fixture.WhenEnsuringBothTypesAreReceived())
            .Then(_ => fixture.ThenTheSubscriptionShouldSelect("accepted", "ready"))
            .And(_ => fixture.ThenThisInstanceShouldHaveCreatedNothing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ExistingSubscription_DoesNotSilentlyAcceptAConflictingCustomRuleCreatedConcurrently(ServiceBusEntityRaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnExistingRuleFor("accepted"))
            .And(_ => fixture.GivenAnotherInstanceAddsACatchAllRuleWithTheSameName())
            .When(_ => fixture.WhenEnsuringBothTypesAreReceived())
            .Then(_ => fixture.ThenTheFailureShouldNameTheRuleAndSubscription())
            .And(_ => fixture.ThenThisInstanceShouldHaveCreatedNothing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnswerQueue_RejectsACompetingCreationWithoutSessions(ServiceBusEntityRaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnotherInstanceCreatesTheAnswerQueue(false))
            .When(_ => fixture.WhenEnsuringTheAnswerQueueExists())
            .Then(_ => fixture.ThenTheFailureShouldExplainWhyTheQueueNeedsSessions())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AnswerQueue_AcceptsACompetingCreationWithSessions(ServiceBusEntityRaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnotherInstanceCreatesTheAnswerQueue(true))
            .When(_ => fixture.WhenEnsuringTheAnswerQueueExists())
            .Then(_ => fixture.ThenTheAnswerQueueShouldRequireSessions())
            .And(_ => fixture.ThenThisInstanceShouldHaveCreatedNothing())
            .BDDfy();
    }

    private static string SelectedType(RuleProperties rule)
    {
        var filter = Assert.IsType<CorrelationRuleFilter>(rule.Filter);
        return Assert.IsType<string>(filter.ApplicationProperties["cloudEvents_type"]);
    }

    [Theory]
    [AutoData]
    public void EnsureCreated_CalledTwice_RunsOnceBeforeAnyOtherHostedService(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatCallsEnsureCreatedTwice())
            .When(_ => fixture.WhenTheServiceProviderIsBuilt())
            .Then(_ => fixture.ThenTheCreationShouldRunBeforeAnyOtherHostedService())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WithoutEnsureCreated_CreatesNothing(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWithoutEnsureCreated())
            .When(_ => fixture.WhenCreatingTheEntitiesWithoutAHost())
            .Then(_ => fixture.ThenNoCreationShouldBeRegistered())
            .And(_ => fixture.ThenNothingShouldBeCreated())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EnsureServiceBusEntitiesCreatedAsync_WithoutAHost_CreatesWhatEnsureCreatedWould(ServiceBusEntityCreationFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatSendsPublishesAndReceivesWithEnsureCreated())
            .When(_ => fixture.WhenCreatingTheEntitiesWithoutAHost())
            .Then(_ => fixture.ThenEveryQueueSentToOrReceivedFromShouldBeCreated())
            .And(_ => fixture.ThenEveryTopicPublishedToOrReceivedFromShouldBeCreated())
            .And(_ => fixture.ThenEachSubscriptionShouldSelectOnlyTheTypesReceivedFromIt())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetRuleName_ForATypeNameThatIsAValidRuleName_UsesItAsItIs(ServiceBusEntityCreationFixture fixture)
    {
        this.When(_ => fixture.WhenNamingTheRuleFor("com.late4dtrain.dinner_is_ready"))
            .Then(_ => fixture.ThenTheRuleNameShouldBe("com.late4dtrain.dinner_is_ready"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetRuleName_ForAFullDotNetName_KeepsItsEndAndAddsAHash(ServiceBusEntityCreationFixture fixture)
    {
        this.When(_ => fixture.WhenNamingTheRuleFor("Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures.ServiceBusEntityCreationFixture+DinnerIsReady"))
            .Then(_ => fixture.ThenTheRuleNameShouldBeAValidRuleNameEndingWithAHash("EntityCreationFixture_DinnerIsReady"))
            .And(_ => fixture.ThenTwoLongTypeNamesThatEndTheSameShouldGetDifferentRuleNames())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void GetRuleName_ForATypeNameWithCharactersRulesCantHave_ReplacesThemAndAddsAHash(ServiceBusEntityCreationFixture fixture)
    {
        this.When(_ => fixture.WhenNamingTheRuleFor("urn:late4dtrain:dinner/ready"))
            .Then(_ => fixture.ThenTheRuleNameShouldBeAValidRuleNameEndingWithAHash("urn_late4dtrain_dinner_ready"))
            .BDDfy();
    }
}
