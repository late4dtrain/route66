using Azure;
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

    // Entra can issue a token before the service sees a new role. Only retry a
    // read-only listing, never the actual setup, delivery or negative tests.
    internal async Task WaitForReadAccessAsync<T>(Func<CancellationToken, AsyncPageable<T>> list,
        CancellationToken cancellationToken = default, TimeSpan? retryDelay = null) where T : notnull
    {
        var remaining = token.ExpiresOn - DateTimeOffset.UtcNow - TimeSpan.FromSeconds(90);
        if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("Insufficient live token lifetime.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining < TimeSpan.FromMinutes(5) ? remaining : TimeSpan.FromMinutes(5));
        for (var attempt = 1; ; attempt++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            request.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                // AsyncPageable is lazy. An empty first page is normal for a fresh deployment.
                var pages = list(request.Token).AsPages(pageSizeHint: 1).GetAsyncEnumerator(request.Token);
                await using var cleanup = pages.ConfigureAwait(false);
                if (!await pages.MoveNextAsync().ConfigureAwait(false))
                    throw new InvalidOperationException("Missing Azure readiness response.");
                request.Token.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception error) when (attempt < 30 && !request.IsCancellationRequested &&
                error is UnauthorizedAccessException or RequestFailedException { Status: 401 or 403 })
            {
                await Task.Delay(retryDelay ?? TimeSpan.FromSeconds(10), deadline.Token).ConfigureAwait(false);
            }
        }
    }
}
