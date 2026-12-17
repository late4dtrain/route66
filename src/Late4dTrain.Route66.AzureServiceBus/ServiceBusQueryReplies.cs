using System;
using System.Collections.Generic;
using System.Linq;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.AzureServiceBus;

/// <summary>Permit only configured answer queues and valid answer sessions.</summary>
public static class ServiceBusQueryReplies
{
    public static QueryReplyPolicy Allow(IEnumerable<string> queues, Func<string, bool>? allowSession = null,
        Func<Exception?, QueryFailure>? mapFailure = null)
    {
        var allowed = new HashSet<string>(queues, StringComparer.Ordinal);
        if (allowed.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 260 || q.Any(char.IsControl)))
            throw new ArgumentException("Supply valid answer queues.", nameof(queues));

        return new QueryReplyPolicy((queue, session) =>
            allowed.Contains(queue) && !string.IsNullOrWhiteSpace(session) && session.Length <= 128 &&
            !session.Any(char.IsControl) && (allowSession?.Invoke(session) ??
                session.Length == 32 && Guid.TryParseExact(session, "N", out _)), mapFailure);
    }
}
