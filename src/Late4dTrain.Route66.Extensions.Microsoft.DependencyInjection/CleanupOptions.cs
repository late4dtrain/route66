using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Opt in to bounded catch-up passes on a maintenance worker. Manual operations retain their original limits.</summary>
public sealed class CleanupOptions
{
    public int PageSize { get; set; } = 1000;
    public int MaxPages { get; set; } = 5;
    public TimeSpan TimeBudget { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan FailureBackoff { get; set; } = TimeSpan.FromSeconds(30);
    public double JitterFraction { get; set; } = 0.1;

    public static CleanupOptions? Read(IConfiguration section) =>
        CapacityConfigurationExtensions.ReadSettings<CleanupOptions>(section, "Cleanup",
            "PageSize", "MaxPages", "TimeBudget", "FailureBackoff", "JitterFraction");

    public CleanupOptions Snapshot()
    {
        var copy = (CleanupOptions)MemberwiseClone();
        if (copy.PageSize is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(PageSize));
        if (copy.MaxPages is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(MaxPages));
        if (!(copy.JitterFraction >= 0 && copy.JitterFraction <= 1)) throw new ArgumentOutOfRangeException(nameof(JitterFraction));
        if (copy.TimeBudget < TimeSpan.FromMilliseconds(1) || copy.TimeBudget > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(TimeBudget));
        if (copy.FailureBackoff < TimeSpan.FromMilliseconds(1) || copy.FailureBackoff > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(FailureBackoff));
        return copy;
    }
}

/// <summary>Single-worker coordinator. The time budget is shared by all pages of one pass.</summary>
public sealed class CleanupSweep
{
    private readonly CleanupOptions _options;
    private readonly TimeProvider _clock;
    private readonly Random _random = new();
    private long? _failed;

    public CleanupSweep(CleanupOptions options, TimeProvider clock)
    {
        _options = options.Snapshot();
        _clock = clock;
    }

    public bool BackingOff => _failed is { } failed && _clock.GetElapsedTime(failed) < _options.FailureBackoff;

    public async Task RunAsync(Func<int, CancellationToken, Task<int>> purge, TimeSpan interval,
        CancellationToken token, bool busy = false)
    {
        token.ThrowIfCancellationRequested();
        if (BackingOff) return;
        var jitter = TimeSpan.FromTicks((long)(interval.Ticks * _options.JitterFraction * _random.NextDouble()));
        if (jitter >= TimeSpan.FromMilliseconds(1)) await _clock.Delay(jitter, token).ConfigureAwait(false);
        var start = _clock.GetTimestamp();
        using var deadline = _clock.CreateCancellationTokenSource(_options.TimeBudget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var progressed = false;
        try
        {
            var pages = busy ? 1 : _options.MaxPages;
            for (var i = 0; i < pages; i++)
            {
                token.ThrowIfCancellationRequested();
                if (_clock.GetElapsedTime(start) >= _options.TimeBudget) break;
                if (await purge(_options.PageSize, linked.Token).ConfigureAwait(false) < _options.PageSize) break;
                progressed = true;
                if (i + 1 < pages) await Task.Yield();
            }
            _failed = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (progressed && deadline.IsCancellationRequested)
        {
            // Normal budget exhaustion after at least one page. A stalled first page still backs off.
            _failed = null;
        }
        catch
        {
            _failed = _clock.GetTimestamp();
            throw;
        }
    }
}
