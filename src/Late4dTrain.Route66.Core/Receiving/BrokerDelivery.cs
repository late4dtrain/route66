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

    public BrokerDelivery(ReceivedMessageProcessor processor, MessageEnvelope envelope, Type contract, CancellationToken token)
    {
        _processor = processor;
        _envelope = envelope;
        Contract = contract;
        Token = token;
        Metadata = new MessageMetadata(envelope);
    }

    public Type Contract { get; }
    public CancellationToken Token { get; }
    public MessageMetadata Metadata { get; }
    public bool ShouldRemember => _hit == false;
    public Task<object> ReadAsync() => _body ??= _processor.DeserializeAsync(_envelope, Contract, Token);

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

        await ReadAsync();
        return true;
    }
}
