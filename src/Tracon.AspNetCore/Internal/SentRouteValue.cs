using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Tracon;

/// <summary>
/// A route value as the caller encoded it. The server decodes every escape of a path except <c>%2F</c>, so an
/// identifier that holds <c>/</c> arrives in its route value still encoded and matches nothing.
/// </summary>
/// <remarks>
/// <para>
/// Every endpoint tagged <c>Tracon</c> is covered by one middleware (<see cref="InvokeAsync"/>), not one handler at a
/// time: a handler that forgot it answered <c>404</c> for a name that exists, or stored a name nobody typed.
/// </para>
/// <para>
/// The segment of the request target is decoded whole, so a literal <c>%2F</c> (sent as <c>%252F</c>) stays one. A
/// target that does not agree with the route value (there is none, or a rewrite changed the path) leaves the route value:
/// an identifier the route did not bind is never acted on.
/// </para>
/// </remarks>
internal static class SentRouteValue
{
    /// <summary>Gives the matched endpoint its route values as the caller sent them.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="next">The rest of the pipeline.</param>
    /// <returns>The task of the rest of the pipeline.</returns>
    /// <remarks>
    /// The values change before the endpoint binds them, so its filters, the access checks among them, and its handler
    /// read the same identifier.
    /// </remarks>
    public static Task InvokeAsync(HttpContext httpContext, RequestDelegate next)
    {
        if (httpContext.GetEndpoint() is RouteEndpoint endpoint
            && httpContext.Request.RouteValues.Values.Any(static value => value is string text && IsEncoded(text))
            && endpoint.Metadata.GetMetadata<ITagsMetadata>() is { } tags
            && tags.Tags.Contains("Tracon", StringComparer.Ordinal))
        {
            Decode(httpContext, endpoint.RoutePattern);
        }

        return next(httpContext);
    }

    private static bool IsEncoded(string value) => value.Contains("%2F", StringComparison.OrdinalIgnoreCase);

    private static void Decode(HttpContext httpContext, RoutePattern pattern)
    {
        var values = httpContext.Request.RouteValues;

        for (var index = 0; index < pattern.PathSegments.Count; index++)
        {
            // Only a parameter that fills one whole segment can be read back from that segment.
            if (pattern.PathSegments[index] is { IsSimple: true } segment
                && segment.Parts[0] is RoutePatternParameterPart { IsCatchAll: false } parameter
                && values[parameter.Name] is string value)
            {
                values[parameter.Name] = Of(httpContext, value, pattern.PathSegments.Count - index - 1);
            }
        }
    }

    /// <summary>Returns the identifier the caller sent for a route value.</summary>
    /// <param name="httpContext">The request.</param>
    /// <param name="routeValue">The value routing bound.</param>
    /// <param name="segmentsAfter">How many path segments follow the value in the route; 0 when it is the last one.</param>
    /// <returns>The decoded identifier, or <paramref name="routeValue"/> when nothing has to be or can be decoded.</returns>
    public static string Of(HttpContext httpContext, string routeValue, int segmentsAfter = 0)
    {
        if (!IsEncoded(routeValue)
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
