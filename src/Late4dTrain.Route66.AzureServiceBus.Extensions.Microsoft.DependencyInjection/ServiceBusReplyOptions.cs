using System;
using System.Linq;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Configuration;

namespace Late4dTrain.Route66.DependencyInjection;

/// <summary>Explicit reply permissions for all untrusted receive routes in a registration.</summary>
public sealed class ServiceBusReplyOptions
{
    public string[] Queues { get; set; } = Array.Empty<string>();
    public bool DenyAll { get; set; }
    public Func<string, bool>? AllowSession { get; set; }
    public Func<Exception?, QueryFailure>? MapFailure { get; set; }

    internal static ServiceBusReplyOptions? Read(IConfiguration section)
    {
        var settings = section.GetChildren().FirstOrDefault(c => c.Key.Equals("StrictReplies", StringComparison.OrdinalIgnoreCase));
        if (settings is null) return null;
        if (settings.Value is not null || !settings.GetChildren().Any())
            throw new InvalidOperationException($"{settings.Path} requires explicit reply permissions.");
        settings.EnsureOnlyKnownSettings("DenyAll", "Queues");
        var policy = new ServiceBusReplyOptions
        {
            DenyAll = settings.GetOptionalFlag("DenyAll"),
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
            : ServiceBusQueryReplies.Allow(Queues, AllowSession, MapFailure);
    }

    private void Validate()
    {
        if (Queues is null || Queues.Any(q => !MessageMetadata.IsValidIdentifier(q) || q != q.Trim() ||
            q.Length > 260 || q.Split('/').Any(part => part is "" or "." or "..") ||
            q.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/'))) ||
            Queues.Distinct(StringComparer.Ordinal).Count() != Queues.Length)
            throw new InvalidOperationException("StrictReplies requires distinct, valid reply queue names.");
        if (DenyAll)
        {
            if (Queues.Length != 0 || AllowSession is not null || MapFailure is not null)
                throw new InvalidOperationException("StrictReplies.DenyAll cannot be combined with reply permissions or a failure mapper.");
            return;
        }

        if (Queues.Length == 0)
            throw new InvalidOperationException("StrictReplies requires Queues or DenyAll.");
    }
}
