using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A copy at the provider belongs to one tenant and one credential: another tenant never names it, a tenant that binds its
/// own key uploads again with that key, and a rewritten binding uploads again.
/// </summary>
/// <remarks>
/// The tenant comes from the request header, the binding from the store and the key from configuration at the moment of the
/// call.
/// </remarks>
public sealed class ProviderFileTenantTests
{
    private const string KeyA = "Tracon:ProviderKeys:tenant-a:Files";
    private const string KeyB = "Tracon:ProviderKeys:tenant-b:Files";

    [Fact]
    public async Task Two_tenants_upload_their_own_copies_with_their_own_keys()
    {
        using var provider = Files();
        await using var host = await StartAsync(provider);
        await BindAsync(host, "tenant-a", KeyA, DateTimeOffset.UtcNow);
        await BindAsync(host, "tenant-b", KeyB, DateTimeOffset.UtcNow);
        var data = ProviderFileHost.Png();
        var ofA = await ProviderFileHost.UploadAsync(host, data, tenant: "tenant-a");
        var ofB = await ProviderFileHost.UploadAsync(host, data, tenant: "tenant-b");

        await ProviderFileHost.RunAsync(host, "a", "tenants-a", ofA, "tenant-a");
        await ProviderFileHost.RunAsync(host, "b", "tenants-b", ofB, "tenant-b");

        provider.Uploads.Select(static upload => upload.Key).ShouldBe(["key-a", "key-b"]);
        provider.Calls.Select(static call => call.Key).ShouldBe(["key-a", "key-b"]);

        foreach (var (call, upload) in provider.Calls.Zip(provider.Uploads))
        {
            FileKeepingModelProvider.NamedFiles(call.Messages).ShouldBe([upload.FileId]);
        }
    }

    [Fact]
    public async Task A_tenant_that_binds_its_own_key_uploads_again_and_so_does_a_rewritten_binding()
    {
        using var provider = Files();
        await using var host = await StartAsync(provider);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png(), tenant: "tenant-a");

        await ProviderFileHost.RunAsync(host, "setup", "byok-1", attachment, "tenant-a");
        await BindAsync(host, "tenant-a", KeyA, DateTimeOffset.UtcNow);
        await ProviderFileHost.RunAsync(host, "own key", "byok-1", tenant: "tenant-a");
        await ProviderFileHost.RunAsync(host, "own key again", "byok-1", tenant: "tenant-a");
        await BindAsync(host, "tenant-a", KeyA, DateTimeOffset.UtcNow.AddMinutes(1));
        await ProviderFileHost.RunAsync(host, "rewritten", "byok-1", tenant: "tenant-a");

        var uploads = provider.Uploads;
        uploads.Select(static upload => upload.Key).ShouldBe([FileKeepingModelProvider.SetupKey, "key-a", "key-a"]);
        provider.Calls.Select(call => FileKeepingModelProvider.NamedFiles(call.Messages).ShouldHaveSingleItem()).ShouldBe(
        [
            uploads[0].FileId,
            uploads[1].FileId,
            uploads[1].FileId,
            uploads[2].FileId,
        ]);

        // The tenant's own key never names the copy the setup key uploaded.
        provider.Calls.Skip(1).ShouldAllBe(static call => string.Equals(call.Key, "key-a", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_tenant_naming_an_attachment_it_does_not_own_uploads_nothing()
    {
        using var provider = Files();
        await using var host = await StartAsync(provider);
        var ofA = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png(), tenant: "tenant-a");
        await ProviderFileHost.RunAsync(host, "a", "steal-a", ofA, "tenant-a");

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{ProviderFileHost.AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "b", AttachmentIds = [ofA] }),
        };
        ProviderFileHost.AddTenant(request, "tenant-b");
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        provider.Uploads.ShouldHaveSingleItem();
        provider.Calls.ShouldHaveSingleItem();
    }

    private static FileKeepingModelProvider Files()
    {
        var provider = new FileKeepingModelProvider();
        provider.Script.EchoesUserMessage();
        return provider;
    }

    private static Task<TraconTestHost> StartAsync(FileKeepingModelProvider provider)
        => ProviderFileHost.StartAsync(
            provider,
            configureTracon: static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }),
            configuration: new ConfigurationBuilder()
                .AddInMemoryCollection([new(KeyA, "key-a"), new(KeyB, "key-b")])
                .Build());

    private static async Task BindAsync(TraconTestHost host, string tenant, string keyName, DateTimeOffset updatedAt)
        => await host.Services.GetRequiredService<ITenantProviderBindingStore>().UpsertAsync(
            new TenantProviderBinding
            {
                TenantId = tenant,
                ProviderName = "files",
                ApiKeyConfigurationName = keyName,
                UpdatedAt = updatedAt,
            },
            TestContext.Current.CancellationToken);
}
