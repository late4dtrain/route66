using FluentAssertions;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class UnitTestFixture
{
    public int _state = 0;
    // GIVEN
    public void Given()
    {
        _state = 1;
    }

    // WHEN
    public void When()
    {
        _state = 2;
    }

    // THEN
    public void Then()
    {
        _state.Should().Be(2);
    }

}
