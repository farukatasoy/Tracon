using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A large attachment is uploaded to the provider once, and every later turn of the conversation names the copy instead of
/// sending the bytes; the history keeps the attachment reference and never the provider's identifier.
/// </summary>
/// <remarks>
/// Crosses the boundaries a unit test cannot: the upload and run endpoints, the event stream, the session store the next
/// turn reads the history from, and the model pipeline the registry builds.
/// </remarks>
public sealed class ProviderFileTurnTests
{
    [Fact]
    public async Task A_large_attachment_is_uploaded_once_and_every_turn_names_the_copy()
    {
        using var provider = Files();
        await using var host = await ProviderFileHost.StartAsync(provider);
        var data = ProviderFileHost.Png();
        var attachment = await ProviderFileHost.UploadAsync(host, data);

        await ProviderFileHost.RunAsync(host, "first", "turns-1", attachment);
        await ProviderFileHost.RunAsync(host, "second", "turns-1");

        var upload = provider.Uploads.ShouldHaveSingleItem();
        upload.Bytes.ShouldBe(data);
        upload.MediaType.ShouldBe("image/png");
        upload.FileName.ShouldBe("chart.png");
        provider.Calls.Count.ShouldBe(2);
        provider.Calls.ShouldAllBe(call => FileKeepingModelProvider.NamedFiles(call.Messages).SequenceEqual(new[] { upload.FileId }));
        provider.Calls.ShouldAllBe(static call => FileKeepingModelProvider.InlineCount(call.Messages) == 0);

        var session = await host.Services.GetRequiredService<ISessionStore>()
            .GetAsync("turns-1", TestContext.Current.CancellationToken);
        var state = session.ShouldNotBeNull().State.GetRawText();
        state.ShouldContain($"/api/attachments/{attachment}");
        state.ShouldNotContain(upload.FileId);

        var inputs = host.Services.GetRequiredService<IRunInputStore>();

        foreach (var run in await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { TenantId = "default" }, TestContext.Current.CancellationToken))
        {
            var input = await inputs.GetAsync("default", run.Id, TestContext.Current.CancellationToken);
            var recorded = System.Text.Json.JsonSerializer.Serialize(input.ShouldNotBeNull().Messages, AIJsonUtilities.DefaultOptions);
            recorded.ShouldNotContain(upload.FileId);
        }
    }

    [Fact]
    public async Task With_the_feature_off_every_turn_sends_the_bytes()
    {
        using var provider = Files();
        await using var host = await ProviderFileHost.StartAsync(provider, enabled: false);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        await ProviderFileHost.RunAsync(host, "first", "off-1", attachment);
        await ProviderFileHost.RunAsync(host, "second", "off-1");

        provider.Uploads.ShouldBeEmpty();
        provider.Calls.ShouldAllBe(static call => FileKeepingModelProvider.InlineCount(call.Messages) == 1);
        provider.Calls.ShouldAllBe(static call => FileKeepingModelProvider.NamedFiles(call.Messages).Count == 0);
    }

    [Fact]
    public async Task An_attachment_below_the_threshold_is_sent_with_the_call()
    {
        using var provider = Files();
        await using var host = await ProviderFileHost.StartAsync(provider);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png(32));

        await ProviderFileHost.RunAsync(host, "small", "small-1", attachment);

        provider.Uploads.ShouldBeEmpty();
        FileKeepingModelProvider.InlineCount(provider.Calls.ShouldHaveSingleItem().Messages).ShouldBe(1);
    }

    [Fact]
    public async Task A_failed_upload_sends_the_bytes_and_the_run_completes_and_the_next_turn_uploads()
    {
        using var provider = Files();
        provider.UploadFault = new HttpRequestException("upload broke", inner: null, HttpStatusCode.InternalServerError);
        await using var host = await ProviderFileHost.StartAsync(provider);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        var events = await ProviderFileHost.RunAsync(host, "first", "broken-1", attachment);

        events.ShouldContain("event: done");
        FileKeepingModelProvider.InlineCount(provider.Calls.ShouldHaveSingleItem().Messages).ShouldBe(1);

        provider.UploadFault = null;
        await ProviderFileHost.RunAsync(host, "second", "broken-1");

        var upload = provider.Uploads.ShouldHaveSingleItem();
        FileKeepingModelProvider.NamedFiles(provider.Calls[^1].Messages).ShouldBe([upload.FileId]);
    }

    /// <summary>
    /// A copy that stopped working (removed at the provider, or the key moved to another account) fails the call for good:
    /// that one call is sent again with the bytes, and the next turn uploads a new copy.
    /// </summary>
    [Fact]
    public async Task A_refused_copy_is_sent_again_with_the_bytes_and_uploaded_anew_next_turn()
    {
        using var provider = Files();
        await using var host = await ProviderFileHost.StartAsync(provider);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());
        await ProviderFileHost.RunAsync(host, "first", "stale-1", attachment);
        var old = provider.Uploads.ShouldHaveSingleItem().FileId;

        provider.CallFault = messages => FileKeepingModelProvider.NamedFiles(messages).Contains(old, StringComparer.Ordinal)
            ? new HttpRequestException("HTTP 404 no such file", inner: null, HttpStatusCode.NotFound)
            : null;

        var events = await ProviderFileHost.RunAsync(host, "second", "stale-1");

        events.ShouldContain("event: done");
        FileKeepingModelProvider.NamedFiles(provider.Calls[1].Messages).ShouldBe([old]);
        FileKeepingModelProvider.InlineCount(provider.Calls[2].Messages).ShouldBe(1);

        await ProviderFileHost.RunAsync(host, "third", "stale-1");

        provider.Uploads.Count.ShouldBe(2);
        FileKeepingModelProvider.NamedFiles(provider.Calls[^1].Messages).ShouldBe([provider.Uploads[1].FileId]);
    }

    /// <summary>The retry sits under the tool loop: a tool that ran before the refusal does not run again.</summary>
    [Fact]
    public async Task A_refusal_after_a_tool_call_sends_only_that_model_call_again()
    {
        var runs = 0;
        using var provider = Files();
        provider.Script.CallsTool("lookup").RespondsWith("done");
        provider.CallFault = static messages =>
            messages.Any(static message => message.Contents.OfType<FunctionResultContent>().Any())
            && FileKeepingModelProvider.NamedFiles(messages).Count > 0
                ? new HttpRequestException("HTTP 400 bad file", inner: null, HttpStatusCode.BadRequest)
                : null;

        await using var host = await ProviderFileHost.StartAsync(
            provider,
            configureTracon: builder => builder
                .AddTool(
                    (Func<Task<string>>)(() =>
                    {
                        Interlocked.Increment(ref runs);
                        return Task.FromResult("found");
                    }),
                    name: "lookup")
                .AddAgent(new AgentDefinition
                {
                    Name = "tool-agent",
                    Instructions = "Use the tool.",
                    Model = new ModelBinding { Provider = provider.Name, Model = "fake-model" },
                    ToolNames = ["lookup"],
                    Origin = AgentDefinitionOrigin.Code,
                }));
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents/tool-agent/run", UriKind.Relative))
        {
            Content = System.Net.Http.Json.JsonContent.Create(new AgentRunRequest { Message = "look", AttachmentIds = [attachment] }),
        };
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var events = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, events);
        events.ShouldContain("event: done");
        runs.ShouldBe(1);
        provider.Calls.Count.ShouldBe(3);
        FileKeepingModelProvider.InlineCount(provider.Calls[2].Messages).ShouldBe(1);
    }

    private static FileKeepingModelProvider Files()
    {
        var provider = new FileKeepingModelProvider();
        provider.Script.EchoesUserMessage();
        return provider;
    }
}
