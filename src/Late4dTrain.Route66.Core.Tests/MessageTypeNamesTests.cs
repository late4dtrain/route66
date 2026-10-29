using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageTypeNamesTests
{
    [Theory]
    [AutoData]
    public void Get_WhenTheTypeIsNamed_ReturnsTheNameFromItsAttributeEvenWithAPrefix(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenThePrefix("com.late4dtrain"))
            .When(_ => fixture.WhenNamingANamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("com.late4dtrain.dinner.ready.v1"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WithAPrefix_ReturnsThePrefixAndTheClassNameInSnakeCase(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenThePrefix("com.late4dtrain"))
            .When(_ => fixture.WhenNamingUnnamedMessages())
            .Then(_ => fixture.ThenEachShouldBeNamedThePrefixAndItsClassNameInSnakeCase())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WhenThePrefixEndsWithADot_DoesNotDoubleIt(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenThePrefix("com.late4dtrain."))
            .When(_ => fixture.WhenNamingAnUnnamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("com.late4dtrain.dinner_cancelled"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WithoutAPrefix_ReturnsTheFullNameWithoutTheAssembly(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenNoPrefix())
            .When(_ => fixture.WhenNamingAnUnnamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("Late4dTrain.Route66.Core.Tests.Fixtures.MessageTypeNamesFixture+DinnerCancelled"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WhenOnlyTheBaseTypeIsNamed_DoesNotInheritItsName(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenNoPrefix())
            .When(_ => fixture.WhenNamingAMessageDerivedFromANamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("Late4dTrain.Route66.Core.Tests.Fixtures.MessageTypeNamesFixture+DinnerIsReadyLate"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WhenTwoTypesWouldShareAName_Throws(MessageTypeNamesFixture fixture)
    {
        this.Given(_ => fixture.GivenThePrefix("com.late4dtrain"))
            .When(_ => fixture.WhenNamingTwoClassesWithTheSameNameFromDifferentNamespaces())
            .Then(_ => fixture.ThenNamingTheSecondShouldFailBecauseTheNameIsTaken())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Constructor_WhenThePrefixIsEmpty_Throws(MessageTypeNamesFixture fixture)
    {
        this.When(_ => fixture.WhenCreatingTheNamesWithAnEmptyPrefix())
            .Then(_ => fixture.ThenCreatingShouldFailBecauseThePrefixIsEmpty())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void MessageTypeAttribute_WhenTheNameIsEmpty_Throws(MessageTypeNamesFixture fixture)
    {
        this.When(_ => fixture.WhenNamingAMessageTypeWithAnEmptyName())
            .Then(_ => fixture.ThenNamingShouldFailBecauseTheNameIsEmpty())
            .BDDfy();
    }
}
