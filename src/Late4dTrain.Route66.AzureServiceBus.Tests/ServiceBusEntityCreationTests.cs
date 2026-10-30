using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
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
