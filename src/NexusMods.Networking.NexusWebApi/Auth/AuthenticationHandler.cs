using NexusMods.Abstractions.NexusWebApi;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Adds the sign-in of the user to every request, and renews it when it has expired.
/// </summary>
internal sealed class AuthenticationHandler(IHttpMessageFactory messageFactory) : DelegatingHandler
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = await messageFactory.GetAuthenticationHeaderValue(cancellationToken);
        return await base.SendAsync(request, cancellationToken);
    }
}
