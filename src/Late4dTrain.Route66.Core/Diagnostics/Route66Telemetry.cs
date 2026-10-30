using System.Diagnostics;
using System.Reflection;

namespace Late4dTrain.Route66.Diagnostics;

// The names to collect Route66's traces and metrics under, e.g. with OpenTelemetry:
// tracing.AddSource(Route66Telemetry.ActivitySourceName) and metrics.AddMeter(Route66Telemetry.MeterName). Nothing is
// recorded unless something listens, so it costs next to nothing when unused.
public static class Route66Telemetry
{
    public const string ActivitySourceName = "Late4dTrain.Route66";
    public const string MeterName = "Late4dTrain.Route66";

    internal static readonly string? Version = typeof(Route66Telemetry).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName, Version);
}
