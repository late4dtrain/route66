using System;
using System.Linq;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

public static class CapacityConfigurationExtensions
{
    public static BrokerQueryOptions? GetBrokerQueryLimits(this IConfiguration section) =>
        ReadSettings<BrokerQueryOptions>(section, "QueryLimits", "TotalTimeout", "MaxPending", "ShutdownTimeout")?.Snapshot();

    public static BrokerCapacityOptions? GetBrokerCapacity(this IConfiguration section)
    {
        var configured = ReadSettings<BrokerCapacityOptions>(section, "Capacity",
            "MaxInFlight", "QueueLimit", "AdmissionTimeout", "RatePerSecond", "Burst",
            "FailureThreshold", "FailureWindow", "BreakDuration", "JitterFraction");
        return configured?.Snapshot();
    }

    internal static T? ReadSettings<T>(IConfiguration section, string name, params string[] keys) where T : class, new()
    {
        var settings = section.GetChildren().FirstOrDefault(child => string.Equals(child.Key, name, StringComparison.OrdinalIgnoreCase));
        if (settings is null) return null;
        if (settings.Value is not null || !settings.GetChildren().Any())
            throw new InvalidOperationException($"{settings.Path} must contain named settings.");
        settings.EnsureOnlyKnownSettings(keys);
        foreach (var child in settings.GetChildren()) settings.GetOptionalSetting(child.Key);
        var options = new T();
        settings.Bind(options);
        return options;
    }
}
