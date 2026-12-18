using System.Text;
using System.Text.Json;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

// The reservation owns the original messages and their handles. A duplicate reads only this
// ledger, even when the immediate payload and all scheduled children have already drained.
internal sealed class ProducerOutbox : IProducerOutbox
{
    private static readonly object CallbackDomain = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly OutboxDispatcher _dispatcher;
    private readonly IProducerOutboxStore _store;
    private string Owner => _dispatcher.Owner;

    public ProducerOutbox(OutboxDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _store = dispatcher.Store as IProducerOutboxStore ??
            throw new InvalidOperationException("This store does not support producer operations.");
    }

    public Task<ProducerResult> ExecuteAsync(string key, string fingerprint, Func<IOutboxWriter, CancellationToken, Task> callback,
        CancellationToken cancellationToken = default) => RunAsync(null, key, fingerprint, callback, cancellationToken);

    public Task<ProducerResult> StageInTransactionAsync(object transaction, string key, string fingerprint,
        Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken cancellationToken = default) =>
        RunAsync(transaction ?? throw new ArgumentNullException(nameof(transaction)), key, fingerprint, callback, cancellationToken);

    public async Task<ProducerResult?> FindAsync(string key, string fingerprint, CancellationToken cancellationToken = default)
    {
        var id = Identity(key, fingerprint);
        CheckAvailable(id);
        cancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.EnsureReadyAsync(cancellationToken);
        var operation = await _store.FindOperationAsync(Owner, id, cancellationToken);
        return operation is null ? null : Duplicate(operation, fingerprint);
    }

    public async Task<bool> CancelAsync(OutboxScheduleHandle handle, CancellationToken cancellationToken = default)
    {
        if (handle is null)
        {
            throw new ArgumentNullException(nameof(handle));
        }
        CheckAvailable(handle.Id);
        cancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.EnsureReadyAsync(cancellationToken);
        return await _store.CancelAsync(Owner, handle.Id, cancellationToken);
    }

    private async Task<ProducerResult> RunAsync(object? borrowed, string key, string fingerprint,
        Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken token)
    {
        if (callback is null)
        {
            throw new ArgumentNullException(nameof(callback));
        }
        var id = Identity(key, fingerprint);
        CheckAvailable(id);
        token.ThrowIfCancellationRequested();
        try
        {
            IOutboxTransaction? transaction;
            if (borrowed is null)
            {
                await _dispatcher.EnsureReadyAsync(token);
                transaction = await _store.BeginAsync(Owner, id, token);
            }
            else
            {
                // Schema setup is a deployment step for borrowed transactions. Opening a second
                // connection here could wait forever on the caller's own connection or locks.
                if (_store is not IBorrowedOutboxStore store)
                {
                    throw new InvalidOperationException("This store cannot join an application transaction.");
                }
                transaction = await store.BeginBorrowedAsync(Owner, id, borrowed, token);
            }

            if (transaction is null)
            {
                if (borrowed is not null)
                {
                    throw new ProducerConflictException();
                }
                var prior = await _store.FindOperationAsync(Owner, id, token)
                    ?? throw new ProducerCommitIndeterminateException();
                var duplicate = Duplicate(prior, fingerprint);
                Count("duplicate");
                return duplicate;
            }

            return await WriteAsync(transaction, borrowed is not null, id, fingerprint, callback, token);
        }
        catch (ProducerConflictException)
        {
            Count("conflict");
            throw;
        }
        catch (ProducerCommitIndeterminateException)
        {
            Count("indeterminate");
            throw;
        }
    }

    private async Task<ProducerResult> WriteAsync(IOutboxTransaction transaction, bool borrowed, string id, string fingerprint,
        Func<IOutboxWriter, CancellationToken, Task> callback, CancellationToken token)
    {
        string? payload;
        Operation operation;
        Exception? commitError = null;
        try
        {
            using var active = new DeliveryReservation(DeliveryReservation.DomainFor(_store), Owner, id);
            using var guard = new DeliveryReservation(CallbackDomain, "producer", "callback");
            var batch = new OutgoingBatch(_dispatcher, transaction);
            try
            {
                batch.Open();
                token.ThrowIfCancellationRequested();
                await callback(batch, token);
            }
            finally
            {
                batch.Close();
            }

            token.ThrowIfCancellationRequested();
            payload = batch.Serialize();
            operation = new Operation
            {
                Version = 1,
                Fingerprint = Digest(fingerprint),
                Generation = batch.Generation,
                MessageIds = batch.MessageIds,
                Schedules = batch.Schedules.Select(s => new OutboxScheduleHandle(s.Id)).ToArray()
            };
            var record = JsonSerializer.Serialize(operation);
            token.ThrowIfCancellationRequested();
            try
            {
                await transaction.CommitAsync(payload, record, batch.Schedules, token);
            }
            catch (Exception error) when (!borrowed)
            {
                commitError = error;
            }
        }
        finally
        {
            try
            {
                await transaction.DisposeAsync();
            }
            catch (Exception error)
            {
                OutboxLog.CleanupFailed(_dispatcher.Logger, error, id);
            }
        }

        if (borrowed)
        {
            Count("staged");
            return operation.Result(ProducerStatus.Staged);
        }

        if (commitError is not null)
        {
            // Verify the generation and the full result before reporting this attempt as
            // committed. A subsequent duplicate must receive the very same IDs and handles.
            string? stored;
            try
            {
                stored = await _store.FindOperationAsync(Owner, id, token);
            }
            catch (Exception lookupError)
            {
                throw new ProducerCommitIndeterminateException(new AggregateException(commitError, lookupError));
            }
            if (stored is null || !operation.Matches(Read(stored)))
            {
                throw new ProducerCommitIndeterminateException(commitError);
            }
        }

        Count("committed");
        if (payload is not null)
        {
            await _dispatcher.TryDispatchAsync(id, token);
        }
        return operation.Result(ProducerStatus.Committed);
    }

    private void CheckAvailable(string id)
    {
        if (DeliveryInfo.Current is not null)
        {
            throw new InvalidOperationException("Use the enrolled handler's outbox inside a handler.");
        }
        DeliveryReservation.CheckAvailable(CallbackDomain, "producer", "callback");
        DeliveryReservation.CheckAvailable(DeliveryReservation.DomainFor(_store), Owner, id);
    }

    private static string Identity(string key, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("An operation key is required.", nameof(key));
        }
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            throw new ArgumentException("A request fingerprint is required.", nameof(fingerprint));
        }
        // Reject invalid UTF-16 instead of hashing the replacement character.
        StrictUtf8.GetByteCount(key);
        StrictUtf8.GetByteCount(fingerprint);
        return DeliveryIdentity.ConsumerKey("producer:v1:" + key);
    }

    private static string Digest(string fingerprint) => DeliveryIdentity.ConsumerKey("fingerprint:v1:" + fingerprint);

    private static ProducerResult Duplicate(string value, string fingerprint)
    {
        var operation = Read(value);
        if (operation.Fingerprint != Digest(fingerprint))
        {
            throw new ProducerConflictException();
        }
        return operation.Result(ProducerStatus.AlreadyCommitted);
    }

    private static Operation Read(string value)
    {
        Operation? operation;
        try
        {
            operation = JsonSerializer.Deserialize<Operation>(value);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            throw new ProducerCommitIndeterminateException(error);
        }
        if (operation is not { Version: 1, Fingerprint.Length: 64, MessageIds: not null, Schedules: not null } ||
            !Guid.TryParseExact(operation.Generation, "N", out _) ||
            operation.MessageIds.Any(id => !MessageMetadata.IsValidIdentifier(id)) ||
            operation.MessageIds.Distinct(StringComparer.Ordinal).Count() != operation.MessageIds.Length ||
            operation.Schedules.Length > operation.MessageIds.Length || operation.Schedules.Any(s => s is null))
        {
            throw new ProducerCommitIndeterminateException();
        }
        return operation;
    }

    private void Count(string outcome)
    {
        // A synchronous listener cannot change the caller's commit result or skip immediate dispatch.
        try { _dispatcher.Operations.Add(1, new KeyValuePair<string, object?>("route66.outcome", outcome)); }
        catch (Exception) { }
    }

    private sealed class Operation
    {
        public int Version { get; set; }
        public string Fingerprint { get; set; } = null!;
        public string Generation { get; set; } = null!;
        public string[] MessageIds { get; set; } = null!;
        public OutboxScheduleHandle[] Schedules { get; set; } = null!;

        public bool Matches(Operation stored) => Generation == stored.Generation && Fingerprint == stored.Fingerprint
            && MessageIds.SequenceEqual(stored.MessageIds) && Schedules.SequenceEqual(stored.Schedules);

        public ProducerResult Result(ProducerStatus status) => new(status, MessageIds, Schedules);
    }
}
