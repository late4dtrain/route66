using System.Security.Claims;

namespace Late4dTrain.Route66.Operations;

/// <summary>An explicit, provider-local set of inspect and repair capabilities. Register a single instance per host.</summary>
public sealed class Route66Management
{
    private readonly Dictionary<(string Owner, string Endpoint), IManagedEndpoint> _endpoints = new();
    private readonly ManagementAuthorization _authorize;
    private readonly IOperationsMonitor? _monitor;
    private readonly bool _allowResume;
    private readonly bool _allowImport;
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _timeout;

    public Route66Management(IEnumerable<IManagedEndpoint> endpoints, ManagementAuthorization authorize,
        IOperationsMonitor? monitor = null, bool allowResume = false, bool allowImport = false,
        int maxConcurrent = 8, TimeSpan? timeout = null)
    {
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _monitor = monitor;
        _allowResume = allowResume;
        _allowImport = allowImport;
        if (maxConcurrent is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _timeout = timeout ?? TimeSpan.FromSeconds(15);
        if (_timeout < TimeSpan.FromMilliseconds(1) || _timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        foreach (var target in endpoints ?? throw new ArgumentNullException(nameof(endpoints)))
        {
            if (!Identifier(target.Owner) || !Identifier(target.Endpoint) ||
                target is IManagedWorkEndpoint { ImportSource: { } source } && !Identifier(source))
                throw new ArgumentException("Use stable route-safe aliases for management bindings.", nameof(endpoints));
            if (!_endpoints.TryAdd((target.Owner, target.Endpoint), target))
                throw new ArgumentException("Duplicate management binding.", nameof(endpoints));
        }
    }

    public Task<ManagedEndpointStatus> StatusAsync(ClaimsPrincipal caller, string owner, string endpoint,
        CancellationToken token = default) =>
        ExecuteAsync(caller, owner, endpoint, ManagementPermission.Inspect, (target, _, _) =>
        {
            var snapshot = target.ObservationAlias is { } alias ? _monitor?.Get(alias) : null;
            if (snapshot is null || snapshot.Kind != ComponentKind.Receiver || snapshot.Owner != owner ||
                (snapshot.Endpoint ?? snapshot.Alias) != endpoint) snapshot = null;
            return Task.FromResult(new ManagedEndpointStatus(owner, endpoint, snapshot));
        }, token);

    public Task<ManagedWorkPage> ListFailedAsync(ClaimsPrincipal caller, string owner, string endpoint,
        string? after = null, int limit = 25, CancellationToken token = default) =>
        ExecuteAsync(caller, owner, endpoint, ManagementPermission.Inspect, (target, _, ct) =>
        {
            if (limit is < 1 or > 100 || after is not null && !Identifier(after))
                throw new ManagementException(ManagementFailure.InvalidRequest);
            return Work(target).ListFailedAsync(after, limit, ct);
        }, token);

    public Task<ManagedWork> PreviewAsync(ClaimsPrincipal caller, string owner, string endpoint, string recordId,
        CancellationToken token = default) =>
        ExecuteAsync(caller, owner, endpoint, ManagementPermission.Inspect, async (target, _, ct) =>
        {
            if (!Identifier(recordId)) throw new ManagementException(ManagementFailure.NotFound);
            return await Work(target).PreviewAsync(recordId, ct) ?? throw new ManagementException(ManagementFailure.NotFound);
        }, token);

    public Task<AcceptedResume> ResumeAsync(ClaimsPrincipal caller, string owner, string endpoint, string recordId,
        string revision, string operationId, string reason, CancellationToken token = default) =>
        ExecuteAsync(caller, owner, endpoint, ManagementPermission.Resume, (target, actor, ct) =>
        {
            if (!Identifier(recordId)) throw new ManagementException(ManagementFailure.NotFound);
            if (!Identifier(revision) || !Identifier(operationId) || !AuditText(reason, 256))
                throw new ManagementException(ManagementFailure.InvalidRequest);
            return Work(target).ResumeAsync(recordId, revision, operationId, reason, actor, ct);
        }, token);

    public Task<int> ImportAsync(ClaimsPrincipal caller, string owner, string endpoint, string source,
        int maximum, CancellationToken token = default) =>
        ExecuteAsync(caller, owner, endpoint, ManagementPermission.Import, (target, _, ct) =>
        {
            var work = Work(target);
            if (work.ImportSource is null || source != work.ImportSource)
                throw new ManagementException(ManagementFailure.NotFound);
            if (maximum is < 1 or > 100) throw new ManagementException(ManagementFailure.InvalidRequest);
            return work.ImportAsync(maximum, ct);
        }, token);

    private static IManagedWorkEndpoint Work(IManagedEndpoint endpoint) =>
        endpoint as IManagedWorkEndpoint ?? throw new ManagementException(ManagementFailure.NotFound);

    private static bool Identifier(string? value) =>
        value is { Length: > 0 and <= 128 } && value != "." && value != ".." &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '-' or '_');

    // Never let a serializer replace an invalid surrogate in the operator or decision.
    private static bool AuditText(string? value, int limit)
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

    private async Task<T> ExecuteAsync<T>(ClaimsPrincipal caller, string owner, string endpoint,
        ManagementPermission permission, Func<IManagedEndpoint, string, CancellationToken, Task<T>> execute,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (caller?.Identity?.IsAuthenticated != true ||
            permission == ManagementPermission.Resume && !_allowResume ||
            permission == ManagementPermission.Import && !_allowImport ||
            !Identifier(owner) || !Identifier(endpoint))
            throw new ManagementException(ManagementFailure.NotFound);
        if (!_slots.Wait(0)) throw new ManagementException(ManagementFailure.Busy);

        // The deadline token only controls our wait. A synchronous cancellation callback
        // installed by application code must not hold the caller or the timer thread.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_timeout);
        var timeout = deadline.Token;
        var execution = new CancellationTokenSource();
        var operation = Task.Run(() => RunAsync(execution.Token));
        var draining = false;
        try
        {
            var result = await operation.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, timeout);
            timeout.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            draining = true;
            _ = CancelAndDrainAsync();
            token.ThrowIfCancellationRequested();
            throw new ManagementException(ManagementFailure.TimedOut);
        }
        finally
        {
            if (!draining) Release();
        }

        void Release()
        {
            execution.Dispose();
            _slots.Release();
        }

        async Task CancelAndDrainAsync()
        {
            try
            {
                await Task.WhenAll(operation, Task.Run(execution.Cancel)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observe late failures without exposing the cancelled request's details.
            }
            finally
            {
                Release();
            }
        }

        async Task<T> RunAsync(CancellationToken ct)
        {
            try
            {
                timeout.ThrowIfCancellationRequested();
                var actor = await _authorize(caller, owner, endpoint, permission, ct);
                timeout.ThrowIfCancellationRequested();
                if (!AuditText(actor, 128) || !_endpoints.TryGetValue((owner, endpoint), out var target))
                    throw new ManagementException(ManagementFailure.NotFound);
                return await execute(target, actor!, ct);
            }
            catch (ManagementException) { throw; }
            catch (Exception)
            {
                timeout.ThrowIfCancellationRequested();
                throw new ManagementException(ManagementFailure.Unavailable);
            }
        }
    }
}
