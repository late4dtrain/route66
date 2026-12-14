using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Receiving;
using Microsoft.Extensions.Caching.Distributed;

namespace Late4dTrain.Route66.DependencyInjection;

// Remembers handled message IDs in an IDistributedCache for a fixed time. Keys name the application by its CloudEvents
// source, so applications sharing a cache each remember their own, and every instance of one application shares them.
internal sealed class DistributedCacheHandledMessageStore : IHandledMessageStore
{
    private static readonly byte[] Handled = { 1 };

    private readonly IDistributedCache _cache;
    private readonly string _keyPrefix;
    private readonly DistributedCacheEntryOptions _entryOptions;

    public DistributedCacheHandledMessageStore(IDistributedCache cache, string applicationSource, TimeSpan window)
    {
        _cache = cache;
        // Old entries only identified a message by ID and cannot safely identify its producer.
        _keyPrefix = $"route66:handled-v2:{applicationSource}:";
        _entryOptions = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = window };
    }

    public async Task<bool> WasHandledAsync(string messageId, CancellationToken cancellationToken = default)
    {
        return await _cache.GetAsync(_keyPrefix + messageId, cancellationToken) is not null;
    }

    public Task RememberAsync(string messageId, CancellationToken cancellationToken = default)
    {
        return _cache.SetAsync(_keyPrefix + messageId, Handled, _entryOptions, cancellationToken);
    }
}
