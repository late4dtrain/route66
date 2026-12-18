using System;
using System.Linq;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Late4dTrain.Route66.RabbitMq;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Explicit reply permissions for all untrusted receive routes in a registration.</summary>
public sealed class RabbitMqReplyOptions
{
    public string[] Queues { get; set; } = Array.Empty<string>();
    public bool DenyAll { get; set; }
    public bool DirectReplyTo { get; set; }
    public Func<Exception?, QueryFailure>? MapFailure { get; set; }

    internal static RabbitMqReplyOptions? Read(IConfiguration section)
    {
        var settings = section.GetChildren().FirstOrDefault(c => c.Key.Equals("StrictReplies", StringComparison.OrdinalIgnoreCase));
        if (settings is null) return null;
        if (settings.Value is not null || !settings.GetChildren().Any())
            throw new InvalidOperationException($"{settings.Path} requires explicit reply permissions.");
        settings.EnsureOnlyKnownSettings("DenyAll", "Queues", "DirectReplyTo");
        var policy = new RabbitMqReplyOptions
        {
            DenyAll = settings.GetOptionalFlag("DenyAll"),
            DirectReplyTo = settings.GetOptionalFlag("DirectReplyTo"),
            Queues = settings.GetOptionalValues("Queues")
        };
        policy.Validate();
        return policy;
    }

    internal QueryReplyPolicy Snapshot(QueryReplyPolicy? custom)
    {
        if (custom is not null)
            throw new InvalidOperationException("Choose either StrictReplies or Replies.");
        Validate();
        return DenyAll ? new QueryReplyPolicy((_, _) => false)
            : RabbitMqQueryReplies.Allow(Queues, DirectReplyTo, MapFailure);
    }

    private void Validate()
    {
        if (Queues is null || Queues.Any(q => !MessageMetadata.IsValidIdentifier(q) || q != q.Trim() ||
            System.Text.Encoding.UTF8.GetByteCount(q) > 255 || q.StartsWith(RabbitMqQueryChannel.DirectReplyTo, StringComparison.Ordinal)) ||
            Queues.Distinct(StringComparer.Ordinal).Count() != Queues.Length)
            throw new InvalidOperationException("StrictReplies requires distinct, valid reply queue names.");
        if (DenyAll)
        {
            if (Queues.Length != 0 || DirectReplyTo || MapFailure is not null)
                throw new InvalidOperationException("StrictReplies.DenyAll cannot be combined with reply permissions or a failure mapper.");
            return;
        }

        if (Queues.Length == 0 && !DirectReplyTo)
            throw new InvalidOperationException("StrictReplies requires Queues, DirectReplyTo or DenyAll.");
    }
}
