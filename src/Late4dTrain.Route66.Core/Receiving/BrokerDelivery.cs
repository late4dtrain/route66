using Late4dTrain.Route66.Execution;

namespace Late4dTrain.Route66.Receiving;

// Shared by all attempts of one broker delivery. Only the dispatcher advances these operations.
internal sealed class BrokerDelivery
{
    private readonly Func<Task<object>> _read;
    private readonly Func<Task<bool>>? _check;
    private Task<object>? _body;
    private bool? _hit;

    public BrokerDelivery(Func<Task<object>> read, Func<Task<bool>>? check)
    {
        _read = read;
        _check = check;
    }

    public bool ShouldRemember => _hit == false;
    public Task<object> ReadAsync() => _body ??= _read();

    public async ValueTask<bool> CheckCacheAsync()
    {
        if (_check is null)
        {
            return false;
        }

        return _hit ??= await _check();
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
