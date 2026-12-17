namespace Late4dTrain.Route66.Recovery;

/// <summary>For deterministic tests only. All handoffs are lost when the process exits.</summary>
public sealed class InMemoryRecoveryStore : IRecoveryStore, IRecoveryWorkQuery
{
    private readonly Dictionary<(string Owner, string Key), RecoveryRow> _rows = new();

    public bool IsDurable => false;

    public Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<RecoveryRow?> FindAsync(string owner, string key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult<RecoveryRow?>(_rows.GetValueOrDefault((owner, key)));
        }
    }

    public Task<bool> TryWriteAsync(RecoveryRow row, string? expectedRevision, long? leaseCutoff, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var key = (row.Owner, row.Key);
            var current = _rows.GetValueOrDefault(key);
            if (current?.Revision != expectedRevision || leaseCutoff.HasValue &&
                (current?.Status != RecoveryStatus.Leased || current.AvailableAt <= leaseCutoff.Value))
            {
                return Task.FromResult(false);
            }
            _rows[key] = row;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<RecoveryWorkGroup>> ReadWorkAsync(string owner, long now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            return Task.FromResult<IReadOnlyList<RecoveryWorkGroup>>(_rows.Values
                .Where(row => row.Owner == owner)
                .GroupBy(row => (row.Status, Ready: row.AvailableAt <= now))
                .Select(group => new RecoveryWorkGroup(group.Key.Status, group.Key.Ready, group.LongCount(),
                    group.Min(row => row.AvailableAt))).ToArray());
        }
    }

    public Task<IReadOnlyList<RecoveryIndex>> ScanAsync(string owner, RecoveryScan scan, long now, string? after, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var rows = _rows.Values.Where(row => row.Owner == owner && string.CompareOrdinal(row.Key, after) > 0);
            var ordered = scan == RecoveryScan.All
                ? rows.OrderBy(row => row.Key, StringComparer.Ordinal)
                : rows.Where(row => row.AvailableAt <= now && (scan == RecoveryScan.Expired
                    ? row.Status == RecoveryStatus.Completed
                    : row.Status is RecoveryStatus.Pending or RecoveryStatus.Leased))
                    .OrderBy(row => row.AvailableAt).ThenBy(row => row.Key, StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<RecoveryIndex>>(ordered.Take(limit)
                .Select(row => new RecoveryIndex(owner, row.Key, row.Revision, row.Status, row.AvailableAt)).ToArray());
        }
    }

    public Task<bool> TryPurgeAsync(string owner, string key, string revision, long now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_rows)
        {
            var row = _rows.GetValueOrDefault((owner, key));
            return Task.FromResult(row?.Status == RecoveryStatus.Completed && row.Revision == revision &&
                row.AvailableAt <= now && _rows.Remove((owner, key)));
        }
    }
}
