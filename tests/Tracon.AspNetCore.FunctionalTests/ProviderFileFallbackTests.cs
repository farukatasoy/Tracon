using System.Net;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A fallback link builds its own pipeline: the primary's file identifier never reaches the fallback provider, which
/// uploads its own copy or receives the bytes.
/// </summary>
public sealed class ProviderFileFallbackTests
{
    [Fact]
    public async Task A_fallback_that_keeps_files_uploads_its_own_copy()
    {
        using var primary = Failing();
        using var secondary = new FileKeepingModelProvider("files-secondary");
        secondary.Script.EchoesUserMessage();
        await using var host = await StartAsync(primary, secondary);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        var events = await ProviderFileHost.RunAsync(host, "go", "fallback-1", attachment);

        events.ShouldContain("event: done");
        var primaryCopy = primary.Uploads.ShouldHaveSingleItem().FileId;
        var secondaryCopy = secondary.Uploads.ShouldHaveSingleItem().FileId;
        string.Equals(secondaryCopy, primaryCopy, StringComparison.Ordinal).ShouldBeFalse();
        FileKeepingModelProvider.NamedFiles(secondary.Calls.ShouldHaveSingleItem().Messages).ShouldBe([secondaryCopy]);
    }

    [Fact]
    public async Task A_fallback_that_keeps_no_files_receives_the_bytes()
    {
        using var primary = Failing();
        using var secondary = new Tracon.Testing.FakeModelProvider("plain");
        secondary.EchoesUserMessage();
        await using var host = await ProviderFileHost.StartAsync(
            primary,
            configureTracon: builder => builder.AddModelProvider(secondary),
            model: Binding("plain"));
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        var events = await ProviderFileHost.RunAsync(host, "go", "fallback-2", attachment);

        events.ShouldContain("event: done");
        var messages = secondary.Requests.ShouldHaveSingleItem().Messages;
        FileKeepingModelProvider.NamedFiles(messages).ShouldBeEmpty();
        FileKeepingModelProvider.InlineCount(messages).ShouldBe(1);
    }

    private static FileKeepingModelProvider Failing()
    {
        var provider = new FileKeepingModelProvider
        {
            // A server error moves to the next link; it is not a refusal of the file, so the bytes are not sent again.
            CallFault = static _ => new HttpRequestException("HTTP 503 busy", inner: null, HttpStatusCode.ServiceUnavailable),
        };
        return provider;
    }

    private static ModelBinding Binding(string fallback)
        => new()
        {
            Provider = "files",
            Model = "fake-model",
            Fallbacks = [new ModelFallback { Provider = fallback, Model = "fake-model" }],
        };

    private static Task<TraconTestHost> StartAsync(FileKeepingModelProvider primary, FileKeepingModelProvider secondary)
        => ProviderFileHost.StartAsync(primary, model: Binding(secondary.Name), others: [secondary]);
}
