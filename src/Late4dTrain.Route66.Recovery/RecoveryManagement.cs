namespace Late4dTrain.Route66.Recovery;

/// <summary>A bounded, metadata-only view. Continue with Next even if concurrent changes left Items empty.</summary>
public sealed class RecoveryQuarantinePage
{
    internal RecoveryQuarantinePage(IReadOnlyList<RecoverySummary> items, string? next)
    {
        Items = items;
        Next = next;
    }

    public IReadOnlyList<RecoverySummary> Items { get; }
    public string? Next { get; }
}

public sealed partial class RecoveryDispatcher
{
    /// <summary>Check the logical ID against this dispatcher's immutable endpoint bindings.</summary>
    public bool HasEndpoint(string endpointId) => _endpoints.ContainsKey(endpointId);

    /// <summary>List one physical page from an endpoint, using the last visible key as the exclusive position.
    /// Use ListQuarantinePageAsync for opaque pagination across changing data.</summary>
    public async Task<IReadOnlyList<RecoverySummary>> ListQuarantinedAsync(string endpointId, string? after = null,
        int limit = 25, CancellationToken token = default)
    {
        ValidatePage(endpointId, limit, token);
        await InitializeAsync(token);
        if (after is not null && (!IsKey(after) || await FindEndpointAsync(endpointId, after, null, token) is null))
            throw new ArgumentException("Invalid endpoint position.", nameof(after));
        return (await PageAsync(endpointId, after, limit, null, token)).Items;
    }

    /// <summary>One indexed page scoped to the actual owner, endpoint, binding and optional management alias.</summary>
    public async Task<RecoveryQuarantinePage> ListQuarantinePageAsync(string endpointId, string? after = null,
        int limit = 25, CancellationToken token = default, string? ownerAlias = null)
    {
        ValidatePage(endpointId, limit, token);
        var scope = SavedDelivery.Hash("quarantine:v1", _owner, endpointId, _endpoints[endpointId].Binding, ownerAlias);
        var position = after is null ? null : RecoveryCursor.Unprotect(_policy.CursorKey, scope, after);
        await InitializeAsync(token);
        return await PageAsync(endpointId, position, limit, scope, token);
    }

    internal static bool IsKey(string key) =>
        key is { Length: 64 } && key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private void ValidatePage(string endpointId, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!HasEndpoint(endpointId)) throw new ArgumentException("Unknown recovery endpoint.", nameof(endpointId));
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (_store is not IRecoveryEndpointQuery)
            throw new NotSupportedException("Scoped quarantine listing requires IRecoveryEndpointQuery.");
    }

    private async Task<RecoveryQuarantinePage> PageAsync(string endpointId, string? after, int limit, string? scope,
        CancellationToken token)
    {
        var page = await ((IRecoveryEndpointQuery)_store).ScanQuarantinedAsync(_owner, endpointId, after, limit, token);
        if (page.Count > limit) throw new InvalidOperationException("The recovery index exceeded its page limit.");
        token.ThrowIfCancellationRequested();
        var results = new List<RecoverySummary>(limit);
        foreach (var entry in page)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Owner != _owner || entry.EndpointId != endpointId || !IsKey(entry.Key) ||
                string.CompareOrdinal(entry.Key, after) <= 0)
                throw new InvalidOperationException("Invalid recovery index position or scope.");
            after = entry.Key;
            if (entry.Status != RecoveryStatus.Quarantined || string.IsNullOrEmpty(entry.Revision)) continue;
            var row = await FindEndpointAsync(endpointId, entry.Key, entry.Revision, token);
            token.ThrowIfCancellationRequested();
            if (row?.Status != RecoveryStatus.Quarantined || row.EndpointId != endpointId ||
                row.Revision != entry.Revision) continue;
            var summary = Summarize(row);
            if (summary.EndpointId == endpointId) results.Add(summary);
        }
        var next = page.Count == limit && scope is not null ? RecoveryCursor.Protect(_policy.CursorKey, scope, after!) : null;
        return new RecoveryQuarantinePage(results, next);
    }

    /// <summary>Return a preview only if the current record belongs to the requested endpoint.</summary>
    public async Task<RecoverySummary?> PreviewEndpointAsync(string endpointId, string key, CancellationToken token = default)
    {
        if (!HasEndpoint(endpointId) || !IsKey(key)) return null;
        await InitializeAsync(token);
        var row = await FindEndpointAsync(endpointId, key, null, token);
        var summary = row is null ? null : Summarize(row);
        return summary?.EndpointId == endpointId ? summary : null;
    }

    private async Task<RecoveryRow?> FindEndpointAsync(string endpointId, string key, string? revision, CancellationToken token)
    {
        // Custom stores retain the single-key operation. The caller still validates the document's endpoint.
        if (_store is not IRecoveryEndpointQuery query) return await FindAsync(key, token);
        var row = await query.FindEndpointAsync(_owner, endpointId, key, revision, token);
        return row is not null && row.Owner == _owner && row.EndpointId == endpointId && row.Key == key ? row : null;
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
