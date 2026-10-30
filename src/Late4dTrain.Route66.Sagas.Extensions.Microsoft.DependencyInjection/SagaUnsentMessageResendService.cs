using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

// Runs the resender every UnsentMessageResendInterval while the host runs.
internal class SagaUnsentMessageResendService : BackgroundService
{
    private readonly SagaUnsentMessageResender _resender;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public SagaUnsentMessageResendService(SagaUnsentMessageResender resender, TimeProvider timeProvider, ILogger logger)
    {
        _resender = resender;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _timeProvider.Delay(_resender.ResendAfter, stoppingToken);
                await _resender.ResendAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Looking for unsent saga messages failed; trying again later.");
            }
        }
    }
}
