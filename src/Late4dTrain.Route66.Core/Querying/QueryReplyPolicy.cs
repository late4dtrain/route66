using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Querying;

/// <summary>Opt-in reply address validation and public errors for one transport registration.</summary>
public sealed class QueryReplyPolicy
{
    private static readonly QueryFailure Unavailable = new("route66.query_failed", "The query could not be answered.");
    private readonly Func<string, string?, bool> _allow;
    private readonly Func<Exception?, QueryFailure>? _mapFailure;

    /// <param name="allow">Allow a destination and optional session. Called before running the query.</param>
    /// <param name="mapFailure">Return only public values. A null exception indicates a rejected request.</param>
    public QueryReplyPolicy(Func<string, string?, bool> allow, Func<Exception?, QueryFailure>? mapFailure = null)
    {
        _allow = allow ?? throw new ArgumentNullException(nameof(allow));
        _mapFailure = mapFailure;
    }

    public bool Allows(string? destination, string? session)
    {
        // Validate before a serializer or broker can replace malformed text with a different address.
        if (!Valid(destination) || session is not null && !Valid(session)) return false;
        try
        {
            return _allow(destination!, session);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal QueryFailure PublicFailure(Exception? error)
    {
        try
        {
            var result = _mapFailure?.Invoke(error);
            if (result is not null && Valid(result.ErrorType, 128) && Valid(result.Message, 512)) return result;
        }
        catch (Exception)
        {
            // Mapping failures must not leak exception details or turn a rejection into a retry.
        }
        return Unavailable;
    }

    private static bool Valid(string? value, int length = int.MaxValue) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= length && !value.Any(char.IsControl) &&
        DeliveryIdentity.IsUnicode(value);
}
