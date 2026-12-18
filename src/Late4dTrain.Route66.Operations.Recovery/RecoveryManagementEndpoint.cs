using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recovery;

namespace Late4dTrain.Route66.Operations.Recovery;

/// <summary>Binds a public management alias to one application-owned recovery endpoint.</summary>
public sealed class RecoveryManagementEndpoint : IManagedWorkEndpoint
{
    private readonly RecoveryDispatcher _dispatcher;
    private readonly IDeadLetterImporter? _importer;

    public RecoveryManagementEndpoint(string owner, string endpoint, RecoveryDispatcher dispatcher,
        string? observationAlias = null, string? importSource = null, IDeadLetterImporter? importer = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        if (!dispatcher.HasEndpoint(endpoint))
            throw new ArgumentException("The dispatcher does not own this endpoint.", nameof(endpoint));
        if ((importSource is null) != (importer is null) ||
            importer is not null && (importer.EndpointId != endpoint || !ReferenceEquals(importer.Recovery, dispatcher)))
            throw new ArgumentException("Bind the dead-letter source to its original dispatcher and endpoint.", nameof(importer));
        Owner = owner;
        Endpoint = endpoint;
        ObservationAlias = observationAlias;
        ImportSource = importSource;
        _importer = importer;
    }

    public string Owner { get; }
    public string Endpoint { get; }
    public string? ObservationAlias { get; }
    public string? ImportSource { get; }

    public async Task<ManagedWorkPage> ListFailedAsync(string? after, int limit, CancellationToken token)
    {
        try
        {
            var page = await _dispatcher.ListQuarantinePageAsync(Endpoint, after, limit, token, Owner);
            return new ManagedWorkPage(page.Items.Select(Project).ToArray(), page.Next);
        }
        catch (ArgumentException error) when (error.ParamName is nameof(after) or nameof(limit))
        {
            throw new ManagementException(ManagementFailure.InvalidRequest);
        }
    }

    public async Task<ManagedWork?> PreviewAsync(string recordId, CancellationToken token)
    {
        if (!IsKey(recordId)) return null;
        var item = await _dispatcher.PreviewEndpointAsync(Endpoint, recordId, token);
        return item?.EndpointId == Endpoint ? Project(item) : null;
    }

    public async Task<AcceptedResume> ResumeAsync(string recordId, string revision, string operationId,
        string reason, string operatorId, CancellationToken token)
    {
        if (!IsKey(recordId)) throw new ManagementException(ManagementFailure.NotFound);
        var item = await _dispatcher.PreviewEndpointAsync(Endpoint, recordId, token);
        if (item?.EndpointId != Endpoint) throw new ManagementException(ManagementFailure.NotFound);
        if (Prior(item) is { } prior) return prior;
        if (!item.CanResume || item.Revision != revision) throw new ManagementException(ManagementFailure.Conflict);

        try
        {
            var audit = await _dispatcher.ResumeEndpointAsync(Endpoint, operatorId, recordId, revision, operationId, reason, token);
            return Accepted(audit);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // A concurrent request may have won, or the store may have lost the acknowledgement.
            // Never submit a blind second write. Only an exact, persisted match proves success.
            var current = await _dispatcher.PreviewEndpointAsync(Endpoint, recordId, token);
            if (current?.EndpointId != Endpoint) throw new ManagementException(ManagementFailure.NotFound);
            if (Prior(current) is { } saved) return saved;
            if (!current.CanResume || current.Revision != revision) throw new ManagementException(ManagementFailure.Conflict);
            throw new ManagementException(ManagementFailure.Unavailable);
        }

        AcceptedResume Accepted(RecoveryAudit entry) => new(recordId, operationId, entry.Revision, entry.ResumedAt);

        AcceptedResume? Prior(RecoverySummary summary)
        {
            var entry = summary.Audit.SingleOrDefault(x => x.OperationId == operationId);
            if (entry is null) return null;
            if (entry.OperatorId != operatorId || entry.PreviousRevision != revision || entry.Reason != reason)
                throw new ManagementException(ManagementFailure.Conflict);
            return Accepted(entry);
        }
    }

    public Task<int> ImportAsync(int maximum, CancellationToken token) =>
        (_importer ?? throw new ManagementException(ManagementFailure.NotFound)).ImportAsync(maximum, token);

    private static bool IsKey(string key) =>
        key is { Length: 64 } && key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static ManagedWork Project(RecoverySummary item)
    {
        // Application-defined defer reasons, contract names and import references can contain customer data.
        var reason = (item.BlockedReason ?? item.ErrorCode) switch
        {
            "identity_conflict" or "unreadable" or "endpoint_missing" or "binding_changed" or
            "contract_missing" or "age_limit" or "attempt_limit" or "handler_missing" or
            "filter_changed" or "permanent" or "processing_error" or "handler_failure" or
            "sequence_gap" or "saga_missing" or "dead_letter" => item.BlockedReason ?? item.ErrorCode,
            _ => "other"
        };
        return new ManagedWork(item.Key, item.Revision, "delivery", item.Status.ToString(), reason,
            item.TotalAttempts, item.FirstFailure, item.AvailableAt, item.CanResume);
    }
}
