namespace Late4dTrain.Route66.Recovery;

public sealed partial class RecoveryDispatcher
{
    /// <summary>Check the logical ID against this dispatcher's immutable endpoint bindings.</summary>
    public bool HasEndpoint(string endpointId) => _endpoints.ContainsKey(endpointId);

    /// <summary>List one endpoint's quarantine, using the last visible key as the exclusive cursor.</summary>
    public async Task<IReadOnlyList<RecoverySummary>> ListQuarantinedAsync(string endpointId, string? after = null,
        int limit = 25, CancellationToken token = default)
    {
        if (!HasEndpoint(endpointId)) throw new ArgumentException("Unknown recovery endpoint.", nameof(endpointId));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        await InitializeAsync(token);
        var results = new List<RecoverySummary>(limit);
        const int scanSize = 100;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // Read only the index for pending, leased and completed records. Cursors for other
            // endpoints remain internal, even when a whole page belongs to another endpoint.
            var page = await _store.ScanAsync(_owner, RecoveryScan.All, Now.UtcDateTime.Ticks, after, scanSize, token);
            foreach (var entry in page)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Owner != _owner || entry.Status != RecoveryStatus.Quarantined) continue;
                var row = await FindAsync(entry.Key, token);
                if (row?.Status != RecoveryStatus.Quarantined) continue;
                var summary = Summarize(row);
                if (summary.EndpointId != endpointId) continue;
                results.Add(summary);
                if (results.Count == limit) return results;
            }
            if (page.Count < scanSize) return results;
            var next = page[page.Count - 1].Key;
            if (string.CompareOrdinal(next, after) <= 0)
                throw new InvalidOperationException("The recovery index did not advance.");
            after = next;
        }
    }

    /// <summary>Check the endpoint on every conditional attempt and save the actor with the operation.</summary>
    public Task<RecoveryAudit> ResumeEndpointAsync(string endpointId, string operatorId, string key, string revision,
        string operationId, string reason, CancellationToken token = default)
    {
        if (!HasEndpoint(endpointId)) throw new ArgumentException("Unknown recovery endpoint.", nameof(endpointId));
        if (!ValidAuditText(operatorId, 128))
            throw new ArgumentException("Supply a short operator ID.", nameof(operatorId));
        return ResumeCoreAsync(endpointId, operatorId, key, revision, operationId, reason, token);
    }

    // Direct dispatcher calls must also reject values that JSON would change during serialization.
    private static bool ValidAuditText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i])) return false;
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsSurrogatePair(value, i)) return false;
            i++;
        }
        return true;
    }
}
