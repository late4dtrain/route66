using Azure.Core;

namespace Late4dTrain.Route66.Testing;

// Only a single data-plane scope can be requested, including on SDK refresh.
internal sealed class LiveAzureCredential(LiveAccessToken token, string scope) : TokenCredential
{
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (requestContext.Scopes is not [var requested] || requested != scope ||
            requestContext.TenantId is { } tenant && !string.Equals(tenant, token.TenantId.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The requested resource is outside this live test.");
        return new AccessToken(token.Value, token.ExpiresOn);
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        ValueTask.FromResult(GetToken(requestContext, cancellationToken));
}
