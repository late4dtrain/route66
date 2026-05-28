using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

[Story(
    AsA = "Developer",
    IWant = "to write unit tests using BDDfy",
    SoThat = "I can ensure my code works as expected"
)]
public class UnitTest1
{
    [Theory]
    [AutoData]
    public void Test1(UnitTestFixture fixture)
    {
        this.Given(_ => fixture.Given())
            .When(_ => fixture.When())
            .Then(_ => fixture.Then())
            .BDDfy();

    }
}
