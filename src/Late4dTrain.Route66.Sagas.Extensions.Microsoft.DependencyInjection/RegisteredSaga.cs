using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.DependencyInjection;

// Shared by registration validation and the outbox resender. Named can run after the message mappings,
// so read the name from the definition instead of taking a snapshot in Add.
internal sealed class RegisteredSaga
{
    private readonly Func<string> _getName;
    private readonly Func<(string? Endpoint, int StateVersion)> _getMapping;

    public RegisteredSaga(Type sagaType, Type stateType, Func<string> getName, Func<(string?, int)> getMapping)
    {
        SagaType = sagaType;
        StateType = stateType;
        _getName = getName;
        _getMapping = getMapping;
    }

    private Type SagaType { get; }
    private Type StateType { get; }
    public string Name => _getName();
    public (string? Endpoint, int StateVersion) Mapping => _getMapping();

    public static void EnsureUniqueNames(IServiceCollection services)
    {
        var names = new Dictionary<string, RegisteredSaga>(StringComparer.Ordinal);
        foreach (var descriptor in services)
        {
            if (descriptor.IsKeyedService || descriptor.ImplementationInstance is not RegisteredSaga saga)
            {
                continue;
            }

            if (names.TryGetValue(saga.Name, out var previous))
            {
                throw new InvalidOperationException(
                    $"Both {previous.SagaType.FullName} ({previous.StateType.FullName}) and {saga.SagaType.FullName} ({saga.StateType.FullName}) use saga name '{saga.Name}'. Give each saga a unique name with Named(...).");
            }

            names.Add(saga.Name, saga);
        }
    }
}
