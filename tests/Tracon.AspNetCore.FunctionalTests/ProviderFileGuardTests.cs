using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// With a content guard registered, nothing leaves for the provider before the guard has decided: attachments are sent
/// with each call, where the guard inspects them, and no copy is uploaded.
/// </summary>
public sealed class ProviderFileGuardTests
{
    [Fact]
    public async Task A_blocked_turn_uploads_nothing()
    {
        using var provider = new FileKeepingModelProvider();
        await using var host = await ProviderFileHost.StartAsync(
            provider,
            configureServices: static services => services.AddSingleton<IContentGuard>(new WordGuard("forbidden")));
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{ProviderFileHost.AgentName}/run", UriKind.Relative),
            new AgentRunRequest { Message = "forbidden", SessionId = "guard-1", AttachmentIds = [attachment] },
            TestContext.Current.CancellationToken);

        _ = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        provider.Calls.ShouldBeEmpty();
        provider.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_allowed_turn_sends_the_bytes_and_uploads_nothing()
    {
        using var provider = new FileKeepingModelProvider();
        await using var host = await ProviderFileHost.StartAsync(
            provider,
            configureServices: static services => services.AddSingleton<IContentGuard>(new WordGuard("forbidden")));
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());

        await ProviderFileHost.RunAsync(host, "first", "guard-2", attachment);
        await ProviderFileHost.RunAsync(host, "second", "guard-2");

        provider.Uploads.ShouldBeEmpty();
        provider.Calls.Count.ShouldBe(2);
        provider.Calls.ShouldAllBe(static call => FileKeepingModelProvider.InlineCount(call.Messages) == 1);
    }

    private sealed class WordGuard(string word) : IContentGuard
    {
        public string Name => "word";

        public ValueTask<ContentGuardResult> InspectAsync(
            ContentGuardContext context,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(context.Text.Contains(word, StringComparison.Ordinal)
                ? ContentGuardResult.Block("word", "A forbidden word.")
                : ContentGuardResult.Allow);
    }
}
