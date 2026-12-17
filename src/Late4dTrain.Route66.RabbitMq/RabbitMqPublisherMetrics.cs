using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Late4dTrain.Route66.Diagnostics;

namespace Late4dTrain.Route66.RabbitMq;

internal sealed class RabbitMqPublisherMetrics
{
    private static readonly ConditionalWeakTable<Route66Metrics, RabbitMqPublisherMetrics> Instruments = new();

    public static RabbitMqPublisherMetrics For(Route66Metrics metrics) =>
        Instruments.GetValue(metrics, key => new RabbitMqPublisherMetrics(key.Meter));

    private RabbitMqPublisherMetrics(Meter meter)
    {
        ChannelRentalDuration = meter.CreateHistogram<double>(
            "route66.rabbitmq.channel.rental.duration", "s", "Time to acquire an exclusive publishing channel.");
        ChannelsCreated = meter.CreateCounter<long>(
            "route66.rabbitmq.channels.created", "{channel}", "Publishing channels created by the pool.");
        ChannelsDiscarded = meter.CreateCounter<long>(
            "route66.rabbitmq.channels.discarded", "{channel}", "Publishing channels discarded by the pool.");
        ChannelsRented = meter.CreateCounter<long>(
            "route66.rabbitmq.channels.rented", "{rental}", "Publisher channel rentals.");
        ChannelsInUse = meter.CreateUpDownCounter<long>(
            "route66.rabbitmq.channels.in_use", "{channel}", "Outstanding publisher channel rentals.");
    }

    private Histogram<double> ChannelRentalDuration { get; }
    private Counter<long> ChannelsCreated { get; }
    private Counter<long> ChannelsDiscarded { get; }
    public Counter<long> ChannelsRented { get; }
    public UpDownCounter<long> ChannelsInUse { get; }

    // A MeterListener runs on the calling thread. A broken listener must never change
    // the result of a send or prevent a lease, channel or semaphore slot being returned.
    public void RecordRental(double seconds)
    {
        try { ChannelRentalDuration.Record(seconds); }
        catch (System.Exception) { }
    }

    public void Created() => Increment(ChannelsCreated);
    public void Discarded() => Increment(ChannelsDiscarded);
    public void Rented() => Increment(ChannelsRented);

    private static void Increment(Counter<long> counter)
    {
        try { counter.Add(1); }
        catch (System.Exception) { }
    }

    public void ChangeInUse(int change)
    {
        try { ChannelsInUse.Add(change); }
        catch (System.Exception) { }
    }
}
