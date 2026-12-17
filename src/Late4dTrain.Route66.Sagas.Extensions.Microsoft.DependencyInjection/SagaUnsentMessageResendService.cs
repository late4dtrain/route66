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
    private readonly SagaRecoveryOperations _operations;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public SagaUnsentMessageResendService(SagaUnsentMessageResender resender, SagaRecoveryOperations operations,
        TimeProvider timeProvider, ILogger logger)
    {
        _resender = resender;
        _operations = operations;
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
                await _operations.MaintainAsync(stoppingToken);
                _operations.Worker.Succeeded(_timeProvider.GetUtcNow());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _operations.Worker.Failed(_timeProvider.GetUtcNow());
                SagaHostingLog.LookingForUnsentMessagesFailed(_logger, exception);
            }
        }
    }
}
