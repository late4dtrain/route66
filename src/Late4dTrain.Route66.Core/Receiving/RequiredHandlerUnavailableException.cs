namespace Late4dTrain.Route66.Receiving;

/// <summary>A required event subscription cannot safely accept deliveries.</summary>
public sealed class RequiredHandlerUnavailableException : InvalidOperationException
{
    internal RequiredHandlerUnavailableException(Type contract, string? endpoint = null, Exception? inner = null)
        : base($"A required event handler for {contract.FullName} is unavailable" +
            (endpoint is null ? "." : $" on '{endpoint}'."), inner)
    {
        Contract = contract;
    }

    public Type Contract { get; }
}
