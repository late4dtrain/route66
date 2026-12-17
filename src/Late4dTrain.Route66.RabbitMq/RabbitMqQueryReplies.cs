using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Late4dTrain.Route66.Querying;

namespace Late4dTrain.Route66.RabbitMq;

/// <summary>Permit only configured reply queues or explicitly enabled broker-generated Direct Reply-to addresses.</summary>
public static class RabbitMqQueryReplies
{
    public static QueryReplyPolicy Allow(IEnumerable<string>? queues = null, bool directReplyTo = false,
        Func<Exception?, QueryFailure>? mapFailure = null)
    {
        var allowed = new HashSet<string>(queues ?? Array.Empty<string>(), StringComparer.Ordinal);
        if (allowed.Any(q => string.IsNullOrWhiteSpace(q) || q.Any(char.IsControl) || Encoding.UTF8.GetByteCount(q) > 255))
            throw new ArgumentException("Supply valid reply queues.", nameof(queues));

        const string prefix = RabbitMqQueryChannel.DirectReplyTo + ".";
        return new QueryReplyPolicy((queue, _) => allowed.Contains(queue) ||
            directReplyTo && queue.StartsWith(prefix, StringComparison.Ordinal) && queue.Length > prefix.Length &&
            Encoding.UTF8.GetByteCount(queue) <= 255 && !queue.Any(char.IsWhiteSpace), mapFailure);
    }
}
