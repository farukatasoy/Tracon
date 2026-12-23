using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tracon;

/// <summary>
/// A route value as the caller encoded it. The server decodes every escape of a path except <c>%2F</c>, so an
/// identifier that holds <c>/</c> arrives in its route value still encoded and matches nothing.
/// </summary>
/// <remarks>
/// The segment of the request target is decoded whole, so a literal <c>%2F</c> (sent as <c>%252F</c>) stays one. A
/// target that does not agree with the route value (there is none, or a rewrite changed the path) leaves the route value:
/// an identifier the route did not bind is never acted on.
/// </remarks>
internal static class SentRouteValue
{
    /// <summary>Returns the identifier the caller sent for a route value.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="routeValue">The value routing bound.</param>
    /// <param name="segmentsAfter">How many path segments follow the value in the route; 0 when it is the last one.</param>
    /// <returns>The decoded identifier, or <paramref name="routeValue"/> when nothing has to be or can be decoded.</returns>
    public static string Of(HttpContext httpContext, string routeValue, int segmentsAfter = 0)
    {
        if (!routeValue.Contains("%2F", StringComparison.OrdinalIgnoreCase)
            || httpContext.Features.Get<IHttpRequestFeature>()?.RawTarget is not { } target)
        {
            return routeValue;
        }

        var query = target.IndexOf('?', StringComparison.Ordinal);
        var segments = (query < 0 ? target : target[..query]).TrimEnd('/').Split('/');

        if (segments.Length <= segmentsAfter)
        {
            return routeValue;
        }

        var decoded = Uri.UnescapeDataString(segments[^(segmentsAfter + 1)]);

        return string.Equals(decoded.Replace("/", "%2F", StringComparison.Ordinal), routeValue, StringComparison.OrdinalIgnoreCase)
            ? decoded
            : routeValue;
    }
}
