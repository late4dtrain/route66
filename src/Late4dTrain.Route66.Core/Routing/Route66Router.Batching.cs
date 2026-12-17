using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Routing;

public partial class Route66Router : IBatchRouter
{
    public Task<IReadOnlyList<BatchOutcome>> SendBatchAsync<T>(IReadOnlyList<BatchItem<T>> items,
        BatchLimits? limits = null, CancellationToken cancellationToken = default) where T : ICommand =>
        DispatchAsync(items, limits, GetCommandTransport<T>(), cancellationToken);

    public Task<IReadOnlyList<BatchOutcome>> PublishBatchAsync<T>(IReadOnlyList<BatchItem<T>> items,
        BatchLimits? limits = null, CancellationToken cancellationToken = default) where T : IEvent =>
        DispatchAsync(items, limits, GetEventTransport<T>(), cancellationToken);

    private static async Task<IReadOnlyList<BatchOutcome>> DispatchAsync<T>(IReadOnlyList<BatchItem<T>> items,
        BatchLimits? limits, object transport, CancellationToken token) where T : IMessage
    {
        token.ThrowIfCancellationRequested();
        if (OutgoingCaptureScope.HasCapture || MessageScope.Current?.RestrictsBatching == true)
            throw new InvalidOperationException("Batching is available only for immediate top-level operations.");
        if (transport is not IBatchTransport sender)
            throw new NotSupportedException("The selected route does not support batching.");

        var batch = new BatchDispatch<T>(items, limits ?? new BatchLimits());
        try
        {
            await sender.SendBatchAsync(batch, token).ConfigureAwait(false);
            return batch.Results();
        }
        catch (OperationCanceledException error) when (batch.Started && token.IsCancellationRequested)
        {
            throw new BatchCanceledException(batch.Results(error), error, token);
        }
        catch (Exception error) when (batch.Started)
        {
            return batch.Results(error);
        }
    }
}
