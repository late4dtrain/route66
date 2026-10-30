using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.InProcess.Tests.Fixtures;

public class InProcessConfigurationFixture
{
    private readonly ConcurrentQueue<Guid> _handled = new();
    private ServiceProvider? _serviceProvider;

    public void GivenAnApplicationWhoseInProcessMessagesAreConfigured()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes("""
                {
                  "Route66": {
                    "MessageTypePrefix": "com.late4dtrain",
                    "InProcess": { "MessageTypes": [ "com.late4dtrain.make_dinner" ] }
                  }
                }
                """)))
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(_handled);
        services.AddTransient<ICommandHandler<MakeDinner>, MakeDinnerHandler>();
        services.AddRoute66(configuration.GetSection("Route66"), route66 => route66.UseInProcess());
        _serviceProvider = services.BuildServiceProvider();
    }

    public void WhenMakeDinnerIsSent()
    {
        _serviceProvider!.GetRequiredService<IRoute66Router>().SendAsync(new MakeDinner(Guid.NewGuid())).GetAwaiter().GetResult();
    }

    public void ThenItsHandlerShouldHaveRun()
    {
        _handled.Should().ContainSingle();
    }

    public sealed record MakeDinner(Guid DinnerId) : ICommand;

    public sealed class MakeDinnerHandler : ICommandHandler<MakeDinner>
    {
        private readonly ConcurrentQueue<Guid> _handled;

        public MakeDinnerHandler(ConcurrentQueue<Guid> handled)
        {
            _handled = handled;
        }

        public Task HandleAsync(IMessageContext<MakeDinner> context, CancellationToken cancellationToken = default)
        {
            _handled.Enqueue(context.Message.DinnerId);
            return Task.CompletedTask;
        }
    }
}
