using System.Security.Claims;

namespace Late4dTrain.Route66.Operations;

public enum ManagementPermission { Inspect, Resume, Import }

/// <summary>Return a stable, non-sensitive operator ID for the exact grant, or null to deny.</summary>
public delegate ValueTask<string?> ManagementAuthorization(ClaimsPrincipal caller, string owner, string endpoint,
    ManagementPermission permission, CancellationToken token);

public enum ManagementFailure { InvalidRequest, NotFound, Conflict, Busy, TimedOut, Unavailable }

/// <summary>Failures intentionally exclude details of authentication, records and infrastructure.</summary>
public sealed class ManagementException : Exception
{
    public ManagementException(ManagementFailure failure) : base(failure.ToString()) => Failure = failure;
    public ManagementFailure Failure { get; }
}

public sealed class ManagedEndpointStatus
{
    internal ManagedEndpointStatus(string owner, string endpoint, Observation? observation)
    {
        Owner = owner;
        Endpoint = endpoint;
        Status = (observation?.Status ?? ComponentStatus.Unknown).ToString();
        Availability = (observation?.Availability ?? Operations.Availability.Unavailable).ToString();
        ActiveCallbacks = observation?.ActiveCallbacks;
        Reason = observation?.Reason ?? "unavailable";
        ObservedAt = observation?.ObservedAt;
        ChangedAt = observation?.ChangedAt;
    }

    public string Owner { get; }
    public string Endpoint { get; }
    public string Status { get; }
    public string Availability { get; }
    public int? ActiveCallbacks { get; }
    public string Reason { get; }
    public DateTimeOffset? ObservedAt { get; }
    public DateTimeOffset? ChangedAt { get; }
}

/// <summary>Redacted preview. Use stable, opaque identifiers and fixed reason codes only.</summary>
public sealed class ManagedWork
{
    public ManagedWork(string recordId, string revision, string kind, string state, string reason, int attempts,
        DateTimeOffset? firstFailure, DateTimeOffset? availableAt, bool canResume)
    {
        RecordId = recordId;
        Revision = revision;
        Kind = kind;
        State = state;
        Reason = reason;
        Attempts = attempts;
        FirstFailure = firstFailure;
        AvailableAt = availableAt;
        CanResume = canResume;
    }

    public string RecordId { get; }
    public string Revision { get; }
    public string Kind { get; }
    public string State { get; }
    public string Reason { get; }
    public int Attempts { get; }
    public DateTimeOffset? FirstFailure { get; }
    public DateTimeOffset? AvailableAt { get; }
    public bool CanResume { get; }
}

public sealed class ManagedWorkPage
{
    public ManagedWorkPage(IReadOnlyList<ManagedWork> items, string? next)
    {
        Items = items;
        Next = next;
    }

    public IReadOnlyList<ManagedWork> Items { get; }
    public string? Next { get; }
}

/// <summary>Confirmation of a persisted resume request. Poll the record to observe delivery.</summary>
public sealed class AcceptedResume
{
    public AcceptedResume(string recordId, string operationId, string revision, DateTimeOffset acceptedAt)
    {
        RecordId = recordId;
        OperationId = operationId;
        Revision = revision;
        AcceptedAt = acceptedAt;
    }

    public string RecordId { get; }
    public string OperationId { get; }
    public string Revision { get; }
    public DateTimeOffset AcceptedAt { get; }
}

/// <summary>Trusted binding for one configured owner and endpoint.</summary>
public interface IManagedEndpoint
{
    string Owner { get; }
    string Endpoint { get; }
    string? ObservationAlias { get; }
}

/// <summary>Expose only a receiver's cached status. For an unnamed receiver use its observation alias as the endpoint.</summary>
public sealed class ObservedEndpoint : IManagedEndpoint
{
    public ObservedEndpoint(string owner, string endpoint, string observationAlias)
    {
        Owner = owner;
        Endpoint = endpoint;
        ObservationAlias = observationAlias;
    }

    public string Owner { get; }
    public string Endpoint { get; }
    public string ObservationAlias { get; }
}

/// <summary>Application-installed work adapter. Only expose it to operators through the authorised facade.</summary>
public interface IManagedWorkEndpoint : IManagedEndpoint
{
    string? ImportSource { get; }

    Task<ManagedWorkPage> ListFailedAsync(string? after, int limit, CancellationToken token);
    Task<ManagedWork?> PreviewAsync(string recordId, CancellationToken token);
    Task<AcceptedResume> ResumeAsync(string recordId, string revision, string operationId, string reason,
        string operatorId, CancellationToken token);
    Task<int> ImportAsync(int maximum, CancellationToken token);
}
