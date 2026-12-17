using System.Diagnostics;
using System.Text.Json;
using AutoFixture.Xunit2;
using Shouldly;
using TestStack.BDDfy;
using Xunit;

namespace Route66.Perf.Tests;

public class WorkloadTests
{
    [Theory]
    [InlineAutoData("--transport rabbitmq --broker-version 4.4")]
    [InlineAutoData("--transport servicebus --external")]
    [InlineAutoData("--profile persistence --receipt saga --store azure_tables")]
    [InlineAutoData("--profile persistence --receipt inbox --store azure_tables --external")]
    [InlineAutoData("--command --subscribers 3")]
    [InlineAutoData("--profile cleanup --receipt saga")]
    [InlineAutoData("--ordered --publishers 2")]
    [InlineAutoData("--profile soak --duration 7200 --rate 1000")]
    [InlineAutoData("--profile soak --duration 86400 --rate 100000")]
    [InlineAutoData("--profile overload --fault restart")]
    [InlineAutoData("--transport rabbitmq --broker-version 4.4 --ordered --workers 2 --external")]
    [InlineAutoData("--profile scaling --receipt outbox --replicas 2 --transport rabbitmq --broker-version 4.4 --external")]
    [InlineAutoData("--rate 0")]
    [InlineAutoData("--arrival-queue -1")]
    [InlineAutoData("--arrival-queue 65537")]
    [InlineAutoData("--heap-check")]
    [InlineAutoData("--heap-check --warmup 10 --profile overload --fault slow --slow-ms 1")]
    [InlineAutoData("--revision invalid")]
    [InlineAutoData("--count 5 --count 7")]
    public void RejectsInvalidRunsBeforeStartingWorkers(string options, Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions(options))
            .When(_ => scenario.WhenParsing())
            .Then(_ => scenario.ThenTheRunWasRejected())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void OverloadUsesFixedArrivalTimesAndContiguousKeySequences(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions("--profile overload --duration 60 --rate 10 --keys 2"))
            .When(_ => scenario.WhenParsing())
            .Then(_ => scenario.ThenBurstAndRecoveryHaveIndependentDeadlines())
            .And(_ => scenario.AndTheManifestHasDeterministicStreams())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void OrderedWorkContinuesTheWarmedStreams(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions("--count 5 --warmup 3 --ordered --keys 2"))
            .When(_ => scenario.WhenParsing())
            .Then(_ => scenario.ThenEachWarmedKeyKeepsItsSessionAndSequence())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void TheSameEffectIsCommittedOnceAcrossRestarts(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenAnEffectAndASecondSubscriber())
            .When(_ => scenario.WhenAReplacementWorkerHandlesBoth())
            .Then(_ => scenario.ThenOnlyTheFirstSubscriberWasADuplicate())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData("--subscribers 3", 12)]
    [InlineAutoData("--command", 4)]
    [InlineAutoData("--warmup 3 --hot --ordered", 4)]
    [InlineAutoData("--profile persistence", 8)]
    [InlineAutoData("--profile persistence --receipt inbox", 8)]
    [InlineAutoData("--profile persistence --receipt outbox", 8)]
    [InlineAutoData("--profile persistence --receipt saga", 8)]
    [InlineAutoData("--profile cleanup --receipt inbox --expired 3 --page-size 2 --pages 2", 8)]
    [InlineAutoData("--profile cleanup --receipt outbox --expired 3 --page-size 2 --pages 2", 8)]
    public void DirectReconcilesTheManifest(string options, int effects, Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions(options + " --count 4 --rate 1000 --drain 1"))
            .When(_ => scenario.WhenRunningDirect())
            .Then(_ => scenario.ThenEveryEffectWasCounted(effects))
            .And(_ => scenario.AndTheReportOmitsMessageData())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void RetentionIsMeasuredOutsideTheTimedWorkload(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions("--warmup 4 --count 5 --rate 100 --heap-check"))
            .When(_ => scenario.WhenRunningDirect())
            .Then(_ => scenario.ThenEveryEffectWasCounted(5))
            .And(_ => scenario.AndTwoFullCollectionsBracketTheMeasuredTraffic())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void PartialCollectionsAreDistinguishedFromFullCollections(bool full, Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenTwoHeapWindows(full))
            .When(_ => scenario.WhenReadingTheWindows())
            .Then(_ => scenario.ThenTheFullCollectionCoverageIsVisible(full))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void LatencySeparatesWaitingInTheDriverFromTheSend(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions("--profile overload --duration 1 --rate 2"))
            .When(_ => scenario.WhenThePublisherQueueBacksUp())
            .Then(_ => scenario.ThenEachStageKeepsItsOwnDuration())
            .And(_ => scenario.AndAnIncompleteBurstCannotClaimToHaveDrained())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void MissingAcknowledgedEffectsAndTimeoutsFailTheRun(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenOptions("--count 2"))
            .When(_ => scenario.WhenOneConfirmationIsMissingItsEffectAndTheOtherTimesOut())
            .Then(_ => scenario.ThenTheReportIncludesBothFailures())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SplitBatchesRetainOnlySuccessfulGroupTimes(Guid id)
    {
        using var scenario = new Scenario(id);
        this.Given(_ => scenario.GivenFourInputsInOneCall())
            .When(_ => scenario.WhenTheLastGroupFails())
            .Then(_ => scenario.ThenOnlyTheFirstThreeHaveTimestamps())
            .BDDfy();
    }

    private sealed class Scenario(Guid id) : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "route66-" + id.ToString("N"));
        private Workload _plan = new() { Count = 1, Subscribers = 2 };
        private string[] _options = [];
        private Exception? _error;
        private Ledger.Row[] _rows = [];
        private int _exit;
        private readonly Attempt[] _attempts = new Attempt[4];
        private SendObservation _send = null!;
        private JsonElement _window;
        private JsonElement Summary => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(_directory, "summary.json")));

        public void GivenOptions(string options) => _options = options.Split(' ');

        public void WhenParsing() => _error = Record.Exception(() => _plan = Workload.Parse(_options).Plan);

        public void ThenTheRunWasRejected()
        {
            _error.ShouldBeOfType<ArgumentException>();
            Directory.Exists(_directory).ShouldBeFalse();
        }

        public void ThenBurstAndRecoveryHaveIndependentDeadlines()
        {
            _error.ShouldBeNull();
            _plan.Count.ShouldBe(3600);
            _plan.Due(300).ShouldBe(60 * Stopwatch.Frequency);
            _plan.Due(900).ShouldBe(120 * Stopwatch.Frequency);
            _plan.Due(2100).ShouldBe(180 * Stopwatch.Frequency);
            _plan.Due(3600).ShouldBe(480 * Stopwatch.Frequency);
        }

        public void AndTheManifestHasDeterministicStreams()
        {
            var next = Workload.Parse(_options).Plan;
            next.RunId.ShouldNotBe(_plan.RunId);
            next.Key(2).ShouldBe(_plan.Key(0));
            next.Key(1).ShouldNotBe(next.Key(2));
            next.Metadata(2).Event.Sequence.ShouldBe(2L);
        }

        public void ThenEachWarmedKeyKeepsItsSessionAndSequence()
        {
            _error.ShouldBeNull();
            var indices = Enumerable.Range(_plan.Count, _plan.Warmup).Concat(Enumerable.Range(0, _plan.Count));
            var streams = indices.GroupBy(_plan.StreamKey).ToList();
            streams.Count.ShouldBe(2);
            foreach (var stream in streams)
                stream.Select(_plan.Sequence).ShouldBe(new long[] { 1, 2, 3, 4 });
        }

        public void GivenAnEffectAndASecondSubscriber()
        {
            Directory.CreateDirectory(_directory);
            using var worker = new Ledger(_plan, _directory, create: true);
            worker.RecordEffect(0, 0, 0);
        }

        public void WhenAReplacementWorkerHandlesBoth()
        {
            using var worker = new Ledger(_plan, _directory, create: false);
            worker.RecordEffect(0, 0, 1);
            worker.RecordEffect(0, 1, 1);
            _rows = worker.Snapshot();
        }

        public void ThenOnlyTheFirstSubscriberWasADuplicate()
        {
            _rows[0].Duplicates.ShouldBe(1);
            _rows[0].Replica.ShouldBe(0);
            _rows[1].Duplicates.ShouldBe(0);
            _rows[1].Replica.ShouldBe(1);
        }

        public async Task WhenRunningDirect()
        {
            _plan = Workload.Parse(_options).Plan;
            _exit = await Program.RunAsync(_plan, _directory, CancellationToken.None);
        }

        public void ThenEveryEffectWasCounted(int effects)
        {
            _exit.ShouldBe(0);
            Summary.GetProperty("distinct").GetInt32().ShouldBe(effects);
            Summary.GetProperty("missingConfirmed").GetInt32().ShouldBe(0);
            File.ReadLines(Path.Combine(_directory, "manifest.jsonl")).Count().ShouldBe(_plan.Count + _plan.Warmup);
            File.ReadLines(Path.Combine(_directory, "deliveries.jsonl")).Count().ShouldBe(_plan.Count * _plan.Subscribers);
        }

        public void AndTheReportOmitsMessageData()
        {
            foreach (var file in Directory.GetFiles(_directory, "*.json*"))
            {
                var content = File.ReadAllText(file);
                content.ShouldNotContain(new string((char)('a' + _plan.Seed % 26), _plan.Payload));
                content.ShouldNotContain("ConnectionString");
            }
        }

        public void AndTwoFullCollectionsBracketTheMeasuredTraffic()
        {
            var checks = Summary.GetProperty("resources").EnumerateObject().Single().Value.GetProperty("heapChecks");
            checks.GetArrayLength().ShouldBe(2);
            checks[0].GetProperty("RetainedBytes").GetInt64().ShouldBeGreaterThan(0L);
            checks[1].GetProperty("RetainedBytes").GetInt64().ShouldBeGreaterThan(0L);
            checks[1].GetProperty("Collection").GetInt64().ShouldBeGreaterThan(checks[0].GetProperty("Collection").GetInt64());
        }

        public void GivenTwoHeapWindows(bool full)
        {
            Directory.CreateDirectory(_directory);
            using var output = new StreamWriter(Path.Combine(_directory, "consumer-0.jsonl"));
            foreach (int start in new[] { 120, 6300 })
                for (int offset = 0; offset < 900; offset++)
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        tick = (start + offset) * Stopwatch.Frequency,
                        fullCollections = (start == 120 ? 0 : 1) + (offset >= 450 && (full || start == 120) ? 1 : 0),
                        liveBytesAfterGC = start == 120 ? 1000 : 1150
                    }));
        }

        public void WhenReadingTheWindows() =>
            _window = JsonSerializer.SerializeToElement(Report.HeapWindows(_directory, 0, 7200)["consumer-0"]);

        public void ThenTheFullCollectionCoverageIsVisible(bool full)
        {
            _window.GetProperty("fullCollectionsInBothWindows").GetBoolean().ShouldBe(full);
            _window.GetProperty("withinTolerance").GetBoolean().ShouldBeFalse();
        }

        public void WhenThePublisherQueueBacksUp()
        {
            Directory.CreateDirectory(_directory);
            _plan = Workload.Parse(_options).Plan;
            var second = Stopwatch.Frequency;
            var attempts = new Attempt[_plan.Count];
            attempts[0] = new Attempt
            {
                Intended = second,
                Offered = 2 * second,
                Started = 4 * second,
                Acknowledged = 8 * second,
                Ended = 9 * second,
                Status = Outcome.Confirmed
            };
            attempts[1].Status = Outcome.DriverFull;
            var rows = new Ledger.Row[_plan.Count];
            rows[0].First = 10 * second;
            Report.Write(_plan, _directory, attempts, rows, []).ShouldBeFalse();
        }

        public void ThenEachStageKeepsItsOwnDuration()
        {
            var durations = Summary.GetProperty("latencyMs");
            double P99(string key) => durations.GetProperty(key).GetProperty("p99").GetDouble();
            P99("offerDelay").ShouldBe(1000d);
            P99("publisherQueue").ShouldBe(2000d);
            P99("driverDelay").ShouldBe(3000d);
            P99("sendToAcknowledgement").ShouldBe(4000d);
            P99("sendToEffect").ShouldBe(6000d);
            P99("effect").ShouldBe(9000d);
        }

        public void AndAnIncompleteBurstCannotClaimToHaveDrained() =>
            Summary.GetProperty("burstDrainSeconds").ValueKind.ShouldBe(JsonValueKind.Null);

        public void WhenOneConfirmationIsMissingItsEffectAndTheOtherTimesOut()
        {
            Directory.CreateDirectory(_directory);
            _plan = Workload.Parse(_options).Plan;
            Attempt[] attempts = [new() { Status = Outcome.Confirmed }, new() { Status = Outcome.Timeout }];
            Report.Write(_plan, _directory, attempts, new Ledger.Row[2], []).ShouldBeFalse();
        }

        public void ThenTheReportIncludesBothFailures()
        {
            Summary.GetProperty("missingConfirmed").GetInt32().ShouldBe(1);
            Summary.GetProperty("outcomes").GetProperty("Timeout").GetInt32().ShouldBe(1);
            Summary.GetProperty("passed").GetBoolean().ShouldBeFalse();
        }

        public void GivenFourInputsInOneCall() => _send = new SendObservation(_attempts, 0, 4);

        public void WhenTheLastGroupFails()
        {
            using var group = new Activity("group").SetTag("messaging.operation.type", "send");
            _send.Confirm(group.SetTag("messaging.batch.message_count", 2));
            _send.Confirm(group.SetTag("messaging.batch.message_count", 1));
            _send.Confirm(group.SetStatus(ActivityStatusCode.Error));
        }

        public void ThenOnlyTheFirstThreeHaveTimestamps()
        {
            _attempts[0].Acknowledged.ShouldBeGreaterThan(0);
            _attempts[1].Acknowledged.ShouldBe(_attempts[0].Acknowledged);
            _attempts[2].Acknowledged.ShouldBeGreaterThanOrEqualTo(_attempts[1].Acknowledged);
            _attempts[3].Acknowledged.ShouldBe(0);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }
}
