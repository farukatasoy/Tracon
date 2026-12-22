using System.Net;
using System.Text;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A request cannot name a file a provider keeps: the identifier would be sent with the server's own key, so a caller
/// who knows the identifier of another caller's file could read it.
/// </summary>
public sealed class ResponsesHostedFileTests
{
    [Theory]
    [InlineData("""{"type":"input_file","file_id":"file-of-someone-else"}""", false)]
    [InlineData("""{"type":"input_image","file_id":"file-of-someone-else"}""", false)]
    [InlineData("""{"type":"input_file","file_id":"file-of-someone-else"}""", true)]
    [InlineData("""{"type":"input_file","file_id":"file-of-someone-else","file_data":"data:application/pdf;base64,JVBERi0xLjQK"}""", false)]
    public async Task A_provider_file_identifier_is_refused_before_the_model_is_called(string part, bool stream)
    {
        using var provider = new FileKeepingModelProvider();
        await using var host = await ProviderFileHost.StartAsync(provider, enabled: false);

        using var response = await host.Client.PostAsync(
            new Uri("/tracon/v1/responses", UriKind.Relative),
            new StringContent(
                $$"""
                {"model":"{{ProviderFileHost.AgentName}}","stream":{{(stream ? "true" : "false")}},
                 "input":[{"role":"user","content":[{"type":"input_text","text":"Read it."},{{part}}]}]}
                """,
                Encoding.UTF8,
                "application/json"),
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        body.ShouldContain("file_id");
        provider.Calls.ShouldBeEmpty();
    }
}
