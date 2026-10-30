using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Routers;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Sends messages that sagas stored but couldn't send: because sending failed after the step was saved, or because the
// application stopped in between. A hosted service runs it on an interval.
internal class SagaUnsentMessageResender
{
    private const int SagasPerRound = 100;

    private readonly ISagaStateStore _store;
    private readonly IRoute66Router _router;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public SagaUnsentMessageResender(ISagaStateStore store, IRoute66Router router, TimeProvider timeProvider, ILogger logger, TimeSpan resendAfter)
    {
        _store = store;
        _router = router;
        _timeProvider = timeProvider;
        _logger = logger;
        ResendAfter = resendAfter;
    }

    // How long a saga's messages may stay unsent before the resender sends them. Shorter than that, they are most likely
    // still being sent by the step that stored them.
    public TimeSpan ResendAfter { get; }

    // Returns how many sagas it found with messages to send.
    public async Task<int> ResendAsync(CancellationToken cancellationToken = default)
    {
        var sagas = await _store.FindWithUnsentMessagesAsync(_timeProvider.GetUtcNow() - ResendAfter, SagasPerRound, cancellationToken);
        foreach (var saga in sagas)
        {
            try
            {
                var stored = await _store.FindAsync(saga.SagaName, saga.SagaKey, cancellationToken);
                if (stored?.UnsentMessages is not null)
                {
                    await UnsentMessages.SendAndClearAsync(_store, _router, saga.SagaName, saga.SagaKey, stored, cancellationToken);
                    SagaLog.UnsentMessagesResent(_logger, saga.SagaName, saga.SagaKey);
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                SagaLog.ResendingFailed(_logger, exception, saga.SagaName, saga.SagaKey);
            }
        }

        return sagas.Count;
    }
}
