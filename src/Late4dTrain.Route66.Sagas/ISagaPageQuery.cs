using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Optional keyset scans for workers and operator inspection. One call reads at most one physical page.</summary>
public interface ISagaPageQuery
{
    /// <summary>
    /// Match the exact name and resume strictly after afterKey in provider order. Filter pending sends by
    /// modification time strictly before cutoff, maintenance by due time at or before cutoff. For timer inspection
    /// include records with pending sends or maintenance regardless of date. Never return state or message bodies.
    /// </summary>
    Task<SagaKeyPage> ReadPageAsync(string sagaName, SagaPageKind kind, DateTimeOffset cutoff, string? afterKey,
        string? continuation, int limit, CancellationToken token = default);
}

public enum SagaPageKind
{
    Pending,
    Maintenance,
    Timers
}

/// <summary>The version observed when selecting the candidate. Workers discard a changed row before sending.</summary>
public sealed class SagaCandidate
{
    public SagaCandidate(string key, string version)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        Version = version ?? throw new ArgumentNullException(nameof(version));
    }

    public string Key { get; }
    public string Version { get; }
}

/// <summary>For a nonempty page, advance by the last key. For an empty nonterminal page return a provider continuation instead.</summary>
public sealed class SagaKeyPage
{
    public SagaKeyPage(IReadOnlyList<SagaCandidate> items, bool hasMore, string? continuation = null)
    {
        Items = items ?? throw new ArgumentNullException(nameof(items));
        HasMore = hasMore;
        if ((items.Count == 0 && hasMore) != (continuation is not null))
            throw new ArgumentException("Only an empty nonterminal page requires a provider continuation.", nameof(continuation));
        Continuation = continuation;
    }

    public IReadOnlyList<SagaCandidate> Items { get; }
    public bool HasMore { get; }
    public string? Continuation { get; }
}

/// <summary>Independent limits for each resend sweep, maintenance sweep and operator listing.</summary>
public sealed class SagaReadLimits
{
    internal static SagaReadLimits Default { get; } = new();

    public SagaReadLimits(int pageSize = 100, int maxPages = 8, int maxRecords = 256, TimeSpan? timeout = null)
    {
        if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        if (maxPages is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maxPages));
        if (maxRecords is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(maxRecords));
        Timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (Timeout < TimeSpan.FromMilliseconds(1) || Timeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        PageSize = pageSize;
        MaxPages = maxPages;
        MaxRecords = maxRecords;
    }

    public int PageSize { get; }
    public int MaxPages { get; }
    public int MaxRecords { get; }
    public TimeSpan Timeout { get; }
}
