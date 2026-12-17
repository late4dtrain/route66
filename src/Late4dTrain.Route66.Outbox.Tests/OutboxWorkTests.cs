using Late4dTrain.Route66.Outbox.Tests.Fixtures;

namespace Late4dTrain.Route66.Outbox.Tests;

public class OutboxWorkTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoReplicasReadTheSameDueWorkWithoutClaimingIt(bool controlledClock)
    {
        var store = new InMemoryOutboxStore(controlledClock ? new Clock() : TimeProvider.System);
        new OutboxWorkFixture(() => store).Run();
    }
}
