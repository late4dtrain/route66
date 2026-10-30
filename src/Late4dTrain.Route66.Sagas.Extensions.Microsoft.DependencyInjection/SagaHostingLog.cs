using System;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.DependencyInjection;

// The sagas' events from this package, in the saga range, 5000–5999; the README's Logging section lists every event.
internal static partial class SagaHostingLog
{
    [LoggerMessage(EventId = 5012, EventName = "LookingForUnsentMessagesFailed", Level = LogLevel.Error,
        Message = "Looking for unsent saga messages failed; trying again later.")]
    public static partial void LookingForUnsentMessagesFailed(ILogger logger, Exception exception);
}
