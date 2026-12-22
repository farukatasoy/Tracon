using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>The host and the HTTP calls the provider file tests share.</summary>
internal static class ProviderFileHost
{
    public const string AgentName = "file-agent";
    public const string TenantHeader = "X-Tracon-Tenant";

    /// <summary>Starts a host whose agent calls <paramref name="provider"/>, with provider files on.</summary>
    public static Task<TraconTestHost> StartAsync(
        FileKeepingModelProvider provider,
        Action<ITraconBuilder>? configureTracon = null,
        Action<IServiceCollection>? configureServices = null,
        bool enabled = true,
        IConfiguration? configuration = null,
        ModelBinding? model = null,
        params FileKeepingModelProvider[] others)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddModelProvider(provider);

                foreach (var other in others)
                {
                    builder.AddModelProvider(other);
                }

                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Answer.",
                    Model = model ?? new ModelBinding { Provider = provider.Name, Model = "fake-model" },
                    Origin = AgentDefinitionOrigin.Code,
                });

                configureTracon?.Invoke(builder);
            },
            configureServices: services =>
            {
                if (configuration is not null)
                {
                    services.AddSingleton(configuration);
                }

                services.Configure<TraconOptions>(options =>
                {
                    options.Attachments.ProviderFiles.Enabled = enabled;
                    options.Attachments.ProviderFiles.MinimumBytes = 64;
                });

                configureServices?.Invoke(services);
            });

    /// <summary>A PNG of at least <paramref name="size"/> bytes; only its signature is checked.</summary>
    public static byte[] Png(int size = 256)
    {
        var data = new byte[size];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(data, 0);
        return data;
    }

    public static async Task<Guid> UploadAsync(TraconTestHost host, byte[] data, string? sessionId = null, string? tenant = null)
    {
        var query = sessionId is null ? string.Empty : $"?sessionId={sessionId}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/attachments{query}", UriKind.Relative));
        AddTenant(request, tenant);
        using var content = new MultipartFormDataContent { { new ByteArrayContent(data), "file", "chart.png" } };
        request.Content = content;

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("id").GetGuid();
    }

    /// <summary>Runs the agent through the streaming endpoint and returns the whole event stream.</summary>
    public static async Task<string> RunAsync(
        TraconTestHost host,
        string message,
        string sessionId,
        Guid? attachmentId = null,
        string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest
            {
                Message = message,
                SessionId = sessionId,
                AttachmentIds = attachmentId is { } id ? [id] : [],
            }),
        };
        AddTenant(request, tenant);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        return body;
    }

    public static void AddTenant(HttpRequestMessage request, string? tenant)
    {
        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }
    }
}
