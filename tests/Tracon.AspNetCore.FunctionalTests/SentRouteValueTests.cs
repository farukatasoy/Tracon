using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Reading a path identifier that holds <c>/</c> from the request target: the value may only come from the segment that
/// bound the route, and a target that does not agree with the route value is not trusted.
/// </summary>
public sealed class SentRouteValueTests
{
    [Theory]
    [InlineData("/api/things/a%2Fb", "a%2Fb", 0, "a/b")]
    [InlineData("/tracon/api/things/a%2Fb/?take=1", "a%2Fb", 0, "a/b")]
    [InlineData("/api/things/a%2fb/export", "a%2fb", 1, "a/b")]
    [InlineData("/api/things/a%252Fb", "a%2Fb", 0, "a%2Fb")]
    [InlineData("/api/things/other%2Fone", "a%2Fb", 0, "a%2Fb")]
    [InlineData("/api/things/a%2Fb/export", "a%2Fb", 0, "a%2Fb")]
    [InlineData("a%2Fb", "a%2Fb", 3, "a%2Fb")]
    [InlineData("", "a%2Fb", 0, "a%2Fb")]
    public void The_value_is_decoded_only_from_the_segment_that_bound_it(
        string rawTarget, string routeValue, int segmentsAfter, string expected)
    {
        var context = new DefaultHttpContext();
        context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = rawTarget;

        SentRouteValue.Of(context, routeValue, segmentsAfter).ShouldBe(expected);
    }
}
