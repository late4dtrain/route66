using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageTypeNamesTests
{
    [Theory]
    [AutoData]
    public void Get_WhenTheTypeIsNamed_ReturnsTheNameFromItsAttribute(MessageTypeNamesFixture fixture)
    {
        this.When(_ => fixture.WhenGettingTheNameOfANamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("com.late4dtrain.dinner.ready.v1"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WhenTheTypeIsNotNamed_ReturnsItsFullNameWithoutTheAssembly(MessageTypeNamesFixture fixture)
    {
        this.When(_ => fixture.WhenGettingTheNameOfAnUnnamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("Late4dTrain.Route66.Core.Tests.Fixtures.MessageTypeNamesFixture+DinnerCancelled"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Get_WhenOnlyTheBaseTypeIsNamed_DoesNotInheritItsName(MessageTypeNamesFixture fixture)
    {
        this.When(_ => fixture.WhenGettingTheNameOfAMessageDerivedFromANamedMessage())
            .Then(_ => fixture.ThenTheNameShouldBe("Late4dTrain.Route66.Core.Tests.Fixtures.MessageTypeNamesFixture+DinnerIsReadyLate"))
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
