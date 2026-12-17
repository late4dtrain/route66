using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Execution;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class OutgoingCaptureTests
{
    [Theory]
    [AutoData]
    public void CaptureIsBoundToTheRouterAndAwaitedLifetime(Guid id)
    {
        using var fixture = new Scenario();
        this.Given(_ => fixture.GivenTwoRouters())
            .When(_ => fixture.WhenPublishingAcrossScopesAsync(id))
            .Then(_ => fixture.ThenOnlyTheActiveRouterWasCaptured(id))
            .And(_ => fixture.ThenEscapedWorkCannotSendAsync())
            .BDDfy();
    }

    private sealed record Notice(Guid Id) : IEvent;

    private sealed class Scenario : IOutgoingMessageCapture, IDisposable
    {
        private readonly List<Guid> _captured = new();
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ServiceProvider _first = null!;
        private ServiceProvider _second = null!;
        private Task _escaped = null!;

        public void GivenTwoRouters()
        {
            var services = new ServiceCollection();
            services.AddRoute66(r => r.UseDirect(d => d.Publish<Notice>()));
            _first = services.BuildServiceProvider();
            _second = services.BuildServiceProvider();
        }

        public async Task WhenPublishingAcrossScopesAsync(Guid id)
        {
            var router = _first.GetRequiredService<IRoute66Router>();
            using (OutgoingCaptureScope.Enter(router, this))
            {
                await router.PublishAsync(new Notice(id));
                using (OutgoingCaptureScope.Suppress())
                {
                    await router.PublishAsync(new Notice(Guid.Empty));
                }
                await _second.GetRequiredService<IRoute66Router>().PublishAsync(new Notice(Guid.Empty));
                await Task.Yield();
                await router.PublishAsync(new Notice(id));
                _escaped = Task.Run(async () =>
                {
                    await _resume.Task;
                    await router.PublishAsync(new Notice(id));
                });
            }
            _resume.SetResult();
            await router.PublishAsync(new Notice(Guid.Empty));
        }

        public void ThenOnlyTheActiveRouterWasCaptured(Guid id) => _captured.ShouldBe(new[] { id, id });

        public async Task ThenEscapedWorkCannotSendAsync()
        {
            var error = await Record.ExceptionAsync(() => _escaped);
            error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("closed");
        }

        public void Send<T>(T message, CancellationToken token) where T : ICommand => throw new NotSupportedException();
        public void Publish<T>(T message, CancellationToken token) where T : IEvent => _captured.Add(((Notice)(object)message).Id);

        public void Dispose()
        {
            _second.Dispose();
            _first.Dispose();
        }
    }
}
