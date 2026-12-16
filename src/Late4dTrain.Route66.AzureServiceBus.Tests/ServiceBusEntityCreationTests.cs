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

    [Fact]
    public async Task ExistingSubscription_AddsTheOtherTypeWithoutReplacingACollidingRule()
    {
        var client = new InMemoryServiceBusAdministrationClient();
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);
        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "orders/ready" });

        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "orders_ready-f6d3f354" });

        var rules = client.Subscriptions[("orders", "board")];
        Assert.Equal(new[] { "orders/ready", "orders_ready-f6d3f354" }, rules.Select(SelectedType));
    }

    [Fact]
    public async Task ExistingSubscription_AcceptsAnEquivalentRuleCreatedConcurrently()
    {
        var client = new InMemoryServiceBusAdministrationClient();
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);
        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "accepted" });
        client.Created.Clear();
        client.RuleCreatedMeanwhile = ServiceBusModelFactory.RuleProperties("ready",
            new CorrelationRuleFilter { ApplicationProperties = { ["cloudEvents_type"] = "ready" } }, null);

        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "accepted", "ready" });

        Assert.Empty(client.Created);
        Assert.Equal(new[] { "accepted", "ready" }, client.Subscriptions[("orders", "board")].Select(SelectedType));
    }

    [Fact]
    public async Task ExistingSubscription_DoesNotSilentlyAcceptAConflictingCustomRuleCreatedConcurrently()
    {
        var client = new InMemoryServiceBusAdministrationClient();
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);
        await creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "accepted" });
        client.Created.Clear();
        client.RuleCreatedMeanwhile = ServiceBusModelFactory.RuleProperties("ready", new TrueRuleFilter(), null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            creator.EnsureSubscriptionCreatedAsync("orders", "board", new[] { "accepted", "ready" }));

        Assert.Contains("Rule 'ready'", error.Message);
        Assert.Contains("board", error.Message);
        Assert.Empty(client.Created);
    }

    [Fact]
    public async Task AnswerQueue_RejectsACompetingCreationWithoutSessions()
    {
        var client = new InMemoryServiceBusAdministrationClient { EverythingIsCreatedMeanwhile = true, CompetingCreatorEnablesSessions = false };
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => creator.EnsureAnswerQueueCreatedAsync("answers"));

        Assert.Contains("Queue answers", error.Message);
        Assert.Contains("doesn't have sessions", error.Message);
    }

    [Fact]
    public async Task AnswerQueue_AcceptsACompetingCreationWithSessions()
    {
        var client = new InMemoryServiceBusAdministrationClient { EverythingIsCreatedMeanwhile = true };
        var creator = new ServiceBusEntityCreator(client, NullLogger.Instance);

        await creator.EnsureAnswerQueueCreatedAsync("answers");

        Assert.Contains("answers", client.SessionQueues);
        Assert.Empty(client.Created);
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
