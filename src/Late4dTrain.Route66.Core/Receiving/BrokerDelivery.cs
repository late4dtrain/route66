using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Receiving;

// Shared by all attempts of one broker delivery. Only the dispatcher advances these operations.
internal sealed class BrokerDelivery
{
    private readonly ReceivedMessageProcessor _processor;
    private readonly MessageEnvelope _envelope;
    private Task<object>? _body;
    private bool? _hit;

    public BrokerDelivery(ReceivedMessageProcessor processor, MessageEnvelope envelope, Type contract, CancellationToken token,
        bool canDefer = false, bool requireEventHandler = false, EventContract? options = null)
    {
        _processor = processor;
        _envelope = envelope;
        Contract = contract;
        Token = token;
        Metadata = options?.Metadata(envelope, canDefer, processor.Endpoint!) ??
            new MessageMetadata(envelope, canDefer, processor.Endpoint);
        RequiresHandler = requireEventHandler || processor.RequiresHandler(contract);
    }

    public Type Contract { get; }
    public CancellationToken Token { get; }
    public MessageMetadata Metadata { get; }
    public Exception? HandlerFailure { get; set; }
    public bool ShouldRemember => _hit == false;
    public bool IsUnhandled { get; private set; }
    public bool IsFiltered { get; set; }
    public bool ConfirmedDuplicate { get; set; }
    public bool RequiresHandler { get; }
    public Task<object> ReadAsync() => _body ??= _processor.DeserializeAsync(_envelope, Contract, Token);

    public void MarkUnhandled() => IsUnhandled = true;

    public async ValueTask<bool> CheckCacheAsync()
    {
        if (!_processor.HasCache)
        {
            return false;
        }

        var hit = _hit ??= await _processor.WasHandledAsync(Metadata, Contract, Token);
        Token.ThrowIfCancellationRequested();
        return hit;
    }

    // Recovery participants need the scoped handler list before deciding whether to consult the cache.
    public async Task<bool> PrepareAsync(ExecutionPolicy? selection)
    {
        if (selection?.HasRecovery == true)
        {
            return true;
        }

        if (selection?.UseBrokerCache != false && await CheckCacheAsync())
        {
            return false;
        }

        // A committed receipt must survive changes to the reader, even for an unnamed command.
        if (selection?.ProbePreviousOwnership != true)
        {
            await ReadAsync();
        }
        return true;
    }
}
