using System.Diagnostics;
using System.Threading.Channels;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client.Exceptions;
#if !BASELINE
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
#endif

namespace Route66.Perf;

internal enum Outcome { Unattempted, Confirmed, Failed, Returned, Timeout, Overloaded, Unknown, DriverFull }

internal struct Attempt
{
    public long Intended, Offered, Started, Acknowledged, Ended;
    public double? AdmissionMs;
    public Outcome Status;
    public string? Failure;
}

internal sealed class Producer(Workload plan, IServiceProvider services)
{
    private readonly IRoute66Router _router = services.GetRequiredService<IRoute66Router>();
    private readonly string _body = new((char)('a' + plan.Seed % 26), plan.Payload);
    public Attempt[] Attempts { get; } = new Attempt[plan.Count + plan.Warmup];

    public async Task RunAsync(CancellationToken token, bool warming = false)
    {
        // A stalled sender cannot move later arrivals. Report exhaustion of the driver separately.
        var work = Channel.CreateBounded<int>(plan.ArrivalCapacity);
        var senders = Enumerable.Range(0, plan.Publishers).Select(_ => SendAsync(work.Reader, token)).ToArray();
        long start = Stopwatch.GetTimestamp();
        int begin = warming ? plan.Count : 0;
        int limit = warming ? plan.Count + plan.Warmup : plan.Count;
        try
        {
            for (int first = begin; first < limit; first += plan.Batch)
            {
                token.ThrowIfCancellationRequested();
                int end = Math.Min(first + plan.Batch, limit);
                for (int i = first; i < end; i++) Attempts[i].Intended = start + plan.Due(i - begin);
                long target = Attempts[end - 1].Intended;
                while (Stopwatch.GetTimestamp() < target)
                {
                    double delay = (target - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
                    if (delay > 0) await Task.Delay(Math.Max(1, (int)delay), token);
                }
                long offered = Stopwatch.GetTimestamp();
                for (int i = first; i < end; i++) Attempts[i].Offered = offered;
                if (!work.Writer.TryWrite(first))
                    for (int i = first; i < end; i++) Attempts[i].Status = Outcome.DriverFull;
            }
        }
        finally
        {
            work.Writer.Complete();
            await Task.WhenAll(senders);
        }
    }

    private async Task SendAsync(ChannelReader<int> work, CancellationToken token)
    {
        await foreach (int first in work.ReadAllAsync(token))
        {
            int end = Math.Min(first + plan.Batch, first >= plan.Count ? Attempts.Length : plan.Count);
            long now = Stopwatch.GetTimestamp();
            for (int i = first; i < end; i++) Attempts[i].Started = now;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(plan.SendTimeoutSeconds));
            var send = plan.Direct ? null : new SendObservation(Attempts, first, end);
            SendObservation.Current.Value = send;
            try
            {
#if !BASELINE
                if (plan.Batch > 1)
                {
                    await BatchAsync(first, end, timeout.Token);
                    continue;
                }
#endif
                using var scope = MessageScope.BeginSendingAs(plan.Metadata(first));
                if (plan.Command) await _router.SendAsync(new Request(first, _body), timeout.Token);
                else await _router.PublishAsync(new Notice(first, _body), timeout.Token);
                Attempts[first].Status = Outcome.Confirmed;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                for (int i = first; i < end; i++)
                {
                    Attempts[i].Failure = error.GetType().Name;
                    Attempts[i].Status = error is OperationCanceledException or TimeoutException ? Outcome.Timeout : Outcome.Failed;
                    if (error is PublishException { IsReturn: true }) Attempts[i].Status = Outcome.Returned;
#if !BASELINE
                    if (error is BrokerOverloadedException) Attempts[i].Status = Outcome.Overloaded;
#endif
                }
            }
            finally
            {
                SendObservation.Current.Value = null;
                long ended = Stopwatch.GetTimestamp();
                for (int i = first; i < end; i++)
                {
                    Attempts[i].Ended = ended;
                    Attempts[i].AdmissionMs = send?.Milliseconds;
                }
            }
        }
    }

#if !BASELINE
    private async Task BatchAsync(int first, int end, CancellationToken token)
    {
        var batch = services.GetRequiredService<IBatchRouter>();
        var limits = new BatchLimits(plan.Batch, plan.BatchBytes);
        var indices = Enumerable.Range(first, end - first);
        IReadOnlyList<BatchOutcome> outcomes;
        try
        {
            outcomes = plan.Command
                ? await batch.SendBatchAsync(indices.Select(i => new BatchItem<Request>(new(i, _body), plan.Metadata(i))).ToArray(), limits, token)
                : await batch.PublishBatchAsync(indices.Select(i => new BatchItem<Notice>(new(i, _body), plan.Metadata(i))).ToArray(), limits, token);
        }
        catch (BatchCanceledException error) { outcomes = error.Outcomes; }

        if (outcomes.Count != end - first) throw new InvalidDataException();
        foreach (var outcome in outcomes)
        {
            int index = first + outcome.Index;
            if (index < first || index >= end || outcome.MessageId != plan.Id(index)) throw new InvalidDataException();
            Attempts[index].Failure = outcome.Error?.GetType().Name;
            Attempts[index].Status = outcome.Status switch
            {
                BatchStatus.Confirmed => Outcome.Confirmed,
                BatchStatus.Unknown => Outcome.Unknown,
                BatchStatus.Unattempted => Outcome.Unattempted,
                _ when outcome.Error is PublishException { IsReturn: true } => Outcome.Returned,
                _ when outcome.Error is BrokerOverloadedException => Outcome.Overloaded,
                _ when outcome.Error is OperationCanceledException or TimeoutException => Outcome.Timeout,
                _ => Outcome.Failed
            };
        }
    }
#endif
}
