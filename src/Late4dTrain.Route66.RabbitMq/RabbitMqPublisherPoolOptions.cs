using System;

namespace Late4dTrain.Route66.RabbitMq;

/// <summary>Limits for one connection's confirmed publisher channels. A size of zero disables pooling.</summary>
public sealed class RabbitMqPublisherPoolOptions
{
    public int Size { get; set; }
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan RentalTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal RabbitMqPublisherPoolOptions Snapshot()
    {
        if (Size < 0 || Size > ushort.MaxValue)
            throw new InvalidOperationException("PublisherPool.Size must be between 0 and 65535.");

        Validate(IdleTimeout, nameof(IdleTimeout));
        Validate(RentalTimeout, nameof(RentalTimeout));
        Validate(ShutdownTimeout, nameof(ShutdownTimeout));
        return (RabbitMqPublisherPoolOptions)MemberwiseClone();
    }

    private static void Validate(TimeSpan duration, string name)
    {
        if (duration < TimeSpan.FromMilliseconds(1) || duration.TotalMilliseconds > int.MaxValue)
            throw new InvalidOperationException($"PublisherPool.{name} must be between 1 and {int.MaxValue} milliseconds.");
    }
}
