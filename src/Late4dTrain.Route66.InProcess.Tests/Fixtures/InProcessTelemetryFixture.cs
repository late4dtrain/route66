using System.Diagnostics;
using System.Diagnostics.Metrics;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessTelemetryFixture
{
    private ServiceProvider? _serviceProvider;
    private MetricCollector<double>? _handlerDurations;
    private ActivityTraceId _traceId;
    private ActivitySpanId _testSpanId;

    public void GivenAnApplicationWithHandlersAndMetrics()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddTransient<IEventHandler<DinnerIsReady>, DinnerIsReadyHandler>();
        services.AddTransient<ICommandHandler<BurnDinner>, BurnDinnerHandler>();
        services.AddRoute66(route66Options => route66Options.UseInProcess(inProcessOptions =>
        {
            inProcessOptions.Receive<MakeDinner>().FromLocal();
            inProcessOptions.Receive<DinnerIsReady>().FromLocal();
            inProcessOptions.Receive<BurnDinner>().FromLocal();
        }));
        _serviceProvider = services.BuildServiceProvider();
        _handlerDurations = new MetricCollector<double>(
            _serviceProvider.GetRequiredService<IMeterFactory>(), Route66Telemetry.MeterName, "route66.handler.duration");
    }

    public void WhenMakeDinnerIsSentWithinATrace()
    {
        SendWithinATrace(router => router.SendAsync(new MakeDinner(Guid.NewGuid())));
    }

    public void WhenACommandWhoseHandlerThrowsIsSentWithinATrace()
    {
        SendWithinATrace(router => router.SendAsync(new BurnDinner(Guid.NewGuid())));
    }

    public void ThenTheCommandsHandleSpanShouldBeAChildOfTheSendersSpan()
    {
        var span = Span("handle MakeDinner");

        span.ParentSpanId.Should().Be(_testSpanId);
        span.Kind.Should().Be(ActivityKind.Internal);
        span.GetTagItem("route66.message.type").Should().Be(typeof(MakeDinner).FullName);
        span.GetTagItem("route66.message.kind").Should().Be("command");
        span.GetTagItem("route66.message.id").Should().NotBeNull();
        span.GetTagItem("route66.message.correlation_id").Should().Be(span.GetTagItem("route66.message.id"));
        span.Status.Should().Be(ActivityStatusCode.Unset);
    }

    public void ThenTheEventsHandleSpanShouldBeAChildOfTheCommandsHandleSpan()
    {
        var commandSpan = Span("handle MakeDinner");
        var eventSpan = Span("handle DinnerIsReady");

        eventSpan.ParentSpanId.Should().Be(commandSpan.SpanId);
        eventSpan.GetTagItem("route66.message.causation_id").Should().Be(commandSpan.GetTagItem("route66.message.id"));
    }

    public void ThenTheHandleSpanShouldRecordTheFailure()
    {
        var span = Span("handle BurnDinner");

        span.Status.Should().Be(ActivityStatusCode.Error);
        span.GetTagItem("error.type").Should().Be(typeof(InvalidOperationException).FullName);
        span.Events.Should().ContainSingle(spanEvent => spanEvent.Name == "exception");
    }

    public void ThenTheHandlerDurationShouldBeRecordedForEachMessage()
    {
        _handlerDurations!.GetMeasurementSnapshot()
            .Select(measurement => (Type: measurement.Tags["route66.message.type"], Kind: measurement.Tags["route66.message.kind"], HasError: measurement.Tags.ContainsKey("error.type")))
            .Should().BeEquivalentTo(new[]
            {
                (typeof(DinnerIsReady).FullName, "event", false),
                (typeof(MakeDinner).FullName, "command", false)
            });
    }

    public void ThenTheHandlerDurationShouldCarryTheErrorType()
    {
        _handlerDurations!.GetMeasurementSnapshot().Should().ContainSingle()
            .Which.Tags.Should().Contain("error.type", typeof(InvalidOperationException).FullName);
    }

    private void SendWithinATrace(Func<IRoute66Router, Task> send)
    {
        using (var testSpan = RecordedSpans.BeginTrace())
        {
            _traceId = testSpan.TraceId;
            _testSpanId = testSpan.SpanId;
            try
            {
                send(_serviceProvider!.GetRequiredService<IRoute66Router>()).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                // BurnDinner's handler fails on purpose.
            }
        }
    }

    private Activity Span(string name)
    {
        return RecordedSpans.In(_traceId).Should().ContainSingle(span => span.DisplayName == name).Subject;
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed record DinnerIsReady(Guid DinnerId) : IEvent;

    public sealed record BurnDinner(Guid DinnerId) : ICommand;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            return context.PublishAsync(new DinnerIsReady(context.Message.DinnerId), cancellationToken);
        }
    }

    public sealed class DinnerIsReadyHandler : IEventHandler<DinnerIsReady>
    {
        public Task HandleAsync(IMessageContext<DinnerIsReady> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class BurnDinnerHandler : ICommandHandler<BurnDinner>
    {
        public Task HandleAsync(IMessageContext<BurnDinner> context, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("The oven caught fire.");
        }
    }
}
