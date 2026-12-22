using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

public static class CapacityConfigurationExtensions
{
    public static BrokerQueryOptions? GetBrokerQueryLimits(this IConfiguration section) =>
        section.ReadSettings<BrokerQueryOptions>("QueryLimits", "TotalTimeout", "MaxPending", "ShutdownTimeout")?.Snapshot();

    public static BrokerCapacityOptions? GetBrokerCapacity(this IConfiguration section)
    {
        var configured = section.ReadSettings<BrokerCapacityOptions>("Capacity",
            "MaxInFlight", "QueueLimit", "AdmissionTimeout", "RatePerSecond", "Burst",
            "FailureThreshold", "FailureWindow", "BreakDuration", "JitterFraction");
        return configured?.Snapshot();
    }
}
