using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Distributed;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

// Keeps entries, with the options they were set with, in memory; or fails every call, like a cache that can't be reached.
public sealed class InMemoryDistributedCache : IDistributedCache
{
    public ConcurrentDictionary<string, (byte[] Value, DistributedCacheEntryOptions Options)> Entries { get; } = new();
    public Exception? FailWith { get; set; }

    public byte[]? Get(string key)
    {
        ThrowIfFailing();
        return Entries.TryGetValue(key, out var entry) ? entry.Value : null;
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
    {
        return Task.FromResult(Get(key));
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        ThrowIfFailing();
        Entries[key] = (value, options);
    }

    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Set(key, value, options);
        return Task.CompletedTask;
    }

    public void Refresh(string key)
    {
        ThrowIfFailing();
    }

    public Task RefreshAsync(string key, CancellationToken token = default)
    {
        Refresh(key);
        return Task.CompletedTask;
    }

    public void Remove(string key)
    {
        ThrowIfFailing();
        Entries.TryRemove(key, out _);
    }

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        Remove(key);
        return Task.CompletedTask;
    }

    private void ThrowIfFailing()
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }
    }
}
