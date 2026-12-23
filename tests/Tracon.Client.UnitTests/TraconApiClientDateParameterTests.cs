using System.Globalization;
using System.Net;
using System.Text;
using Tracon.Client.Generated;

namespace Tracon.Client.UnitTests;

/// <summary>
/// A date parameter reaches the server as the instant the caller meant: the server reads a value without an offset as UTC,
/// so a local time sent without one moves the window by the offset.
/// </summary>
public sealed class TraconApiClientDateParameterTests
{
    [Theory]
    [InlineData("2026-03-01T12:00:00.1234567+03:00")]
    [InlineData("2026-03-01T12:00:00.0000000-05:30")]
    [InlineData("2026-03-01T12:00:00.0000000+00:00")]
    public async Task A_date_parameter_carries_its_offset_and_its_fraction(string value)
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/tracon/") };
        var sent = DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture);

        await new TraconApiClient(http).TraconListRunsAsync(startedAfter: sent, cancellationToken: TestContext.Current.CancellationToken);

        var query = handler.Requested.ShouldNotBeNull().Query.TrimStart('?').Split('&')
            .Select(static pair => pair.Split('='))
            .ToDictionary(static pair => pair[0], static pair => pair[1], StringComparer.Ordinal);

        // The '+' of an offset is encoded; written as it is, a server reads it as a space.
        query["startedAfter"].ShouldNotContain("+");
        var received = DateTimeOffset.Parse(
            Uri.UnescapeDataString(query["startedAfter"]),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal);
        received.ShouldBe(sent);
        received.Offset.ShouldBe(sent.Offset);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Uri? Requested { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json"),
            });
        }
    }
}
