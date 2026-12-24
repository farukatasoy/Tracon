using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>An agent defined in code can have a name that holds <c>/</c>, which a client sends percent-encoded.</summary>
/// <remarks>Kestrel, not the test server: the name is read from the request target, which the test server does not give.</remarks>
public sealed class AGUISlashNameTests
{
    [Fact]
    public async Task An_agent_whose_name_holds_a_slash_answers_a_run()
    {
        var token = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddTracon()
            .AddModelProvider(new FakeModelProvider("echo").EchoesUserMessage())
            .AddAgent(TestAgents.Definition("support/v2", "echo"));

        await using var app = builder.Build();
        app.MapTracon("/tracon");
        app.MapTraconAGUI("/tracon/agui");
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        using var response = await client.PostAsJsonAsync(
            new Uri("/tracon/agui/support%2Fv2", UriKind.Relative), AGUIInputs.User("t-1", "hello"), token);

        var body = await response.Content.ReadAsStringAsync(token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldContain("RUN_FINISHED");
    }
}
