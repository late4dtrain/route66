using Late4dTrain.Route66.Abstractions.Messages;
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

    public Task ReadUnhandledAsync()
    {
        IsUnhandled = true;
        return ReadAsync();
    }

    public async ValueTask<bool> CheckCacheAsync()
    {
        if (!_processor.HasCache)
        {
            return false;
        }

        return _hit ??= await _processor.WasHandledAsync(Metadata, Contract, Token);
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

        // An independent group may still have a receipt from an earlier deployment.
        // A deferred command is known to require the ordinary boundary.
        if (selection?.ProbePreviousOwnership != true ||
            selection.DeferCommandActivation && !selection.InspectCommandFactory && typeof(ICommand).IsAssignableFrom(Contract))
        {
            await ReadAsync();
        }
        return true;
    }
}
