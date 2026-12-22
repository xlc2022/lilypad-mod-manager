using JetBrains.Annotations;
using Microsoft.Extensions.Logging;

namespace NexusMods.Sdk;

/// <summary>
/// Extension methods for <see cref="IOSInterop"/>.
/// </summary>
[PublicAPI]
public static class OSInteropExtensions
{
    /// <summary>
    /// Opens a link that someone else wrote, such as the author of a mod or a collection. Only web pages are opened:
    /// other kinds of links can start programs.
    /// </summary>
    public static void OpenWebPage(this IOSInterop osInterop, Uri uri, ILogger logger)
    {
        if (uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            osInterop.OpenUri(uri);
        else
            logger.LogWarning("Didn't open the link `{Uri}`, because it isn't a web page", uri);
    }
}
