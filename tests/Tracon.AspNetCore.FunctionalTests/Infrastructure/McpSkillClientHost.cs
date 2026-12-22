using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>A Tracon that reads remote skills: the client side of the remote skill tests.</summary>
internal static class McpSkillClientHost
{
    public const string Server = "remote";

    /// <summary>Starts a client host with the given servers registered and their tools listed.</summary>
    /// <param name="servers">Each tenant's server named <see cref="Server"/>.</param>
    /// <param name="configureTracon">Registers the model providers and agents.</param>
    /// <param name="configureServices">Further services.</param>
    public static async Task<TraconTestHost> StartAsync(
        IReadOnlyList<(string Tenant, Uri Endpoint)> servers,
        Action<ITraconBuilder> configureTracon,
        Action<IServiceCollection>? configureServices = null)
    {
        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseMcp();
                configureTracon(builder);
            },
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                configureServices?.Invoke(services);
            });

        try
        {
            var store = host.Services.GetRequiredService<IMcpServerStore>();
            var tenants = host.Services.GetRequiredService<ITenantStore>();

            foreach (var (tenant, endpoint) in servers)
            {
                if (!string.Equals(tenant, "default", StringComparison.Ordinal))
                {
                    await tenants.SaveAsync(new TenantDescriptor { Id = Guid.NewGuid(), Slug = tenant, DisplayName = tenant }, TestContext.Current.CancellationToken);
                }

                await store.SaveAsync(
                    new McpServerDefinition { Id = Guid.NewGuid(), TenantId = tenant, Name = Server, Endpoint = endpoint },
                    TestContext.Current.CancellationToken);
            }

            await host.Services.GetRequiredService<IMcpToolRefresher>().RefreshAsync(TestContext.Current.CancellationToken);

            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A model that loads one skill and then repeats what the tool returned.</summary>
    public static FakeModelProvider Loads(string provider, string skill)
        => new FakeModelProvider(provider).CallsTool("load_skill", new { skillName = skill }).EchoesLastToolResult();

    /// <summary>An agent request that names one remote skill.</summary>
    public static AgentDefinitionRequest Agent(string name, string provider, params McpSkillReference[] skills)
        => new()
        {
            Name = name,
            Instructions = "Follow the skills.",
            Model = new ModelBinding { Provider = provider, Model = "local-1" },
            McpSkills = skills,
        };

    public static McpSkillReference Reference(string skill, string? pin = null)
        => new() { Server = Server, Name = skill, ContentSha256 = pin };

    public static async Task<(HttpStatusCode Status, string Body)> SaveAsync(TraconTestHost host, AgentDefinitionRequest request, string? tenant = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/agents", UriKind.Relative))
        {
            Content = JsonContent.Create(request),
        };

        return await SendAsync(host, message, tenant);
    }

    /// <summary>
    /// Runs the agent once: the skill tool asks for approval, the approval is answered, and the run ends.
    /// Returns the body of each of the two requests.
    /// </summary>
    public static async Task<(string Asked, string Answered)> RunAndApproveAsync(
        TraconTestHost host,
        string agent,
        string session,
        string? tenant = null)
    {
        var asked = await RunAsync(host, agent, new AgentRunRequest { Message = "go", SessionId = session }, tenant);
        var pending = await PendingRequestIdsAsync(host, session, tenant);
        var requestId = pending.ShouldHaveSingleItem("load_skill asks for approval: " + asked);
        var answered = await RunAsync(
            host,
            agent,
            new AgentRunRequest { SessionId = session, Approvals = [new ToolApprovalDecision { RequestId = requestId, Approved = true }] },
            tenant);

        return (asked, answered);
    }

    public static async Task<string> RunAsync(TraconTestHost host, string agent, AgentRunRequest request, string? tenant = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(request),
        };

        var (status, body) = await SendAsync(host, message, tenant);
        status.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain("event: error", Case.Sensitive);

        return body;
    }

    /// <summary>What the last model call was given as the result of <c>load_skill</c>.</summary>
    public static string? ToolResult(FakeModelProvider provider)
        => provider.Requests[^1].Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .LastOrDefault()?.Result?.ToString();

    public static async Task<IReadOnlyList<RunRecord>> RunsAsync(TraconTestHost host, string session)
        => await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { SessionId = session }, TestContext.Current.CancellationToken);

    public static async Task<IReadOnlyList<(string Entity, string Reason)>> RejectionsAsync(TraconTestHost host, string? tenant = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/audit?action=mcp.skill.rejected", UriKind.Relative));
        var (status, body) = await SendAsync(host, message, tenant);
        status.ShouldBe(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var entries = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement
            : document.RootElement.GetProperty("items");

        return [.. entries.EnumerateArray().Select(static entry => (
            entry.GetProperty("entity").GetString()!,
            entry.GetProperty("after").ToString()))];
    }

    public static async Task<string[]> PendingRequestIdsAsync(TraconTestHost host, string session, string? tenant = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"/tracon/api/sessions/{session}", UriKind.Relative));
        var (status, body) = await SendAsync(host, message, tenant);
        status.ShouldBe(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);

        return [.. document.RootElement.GetProperty("pendingRequestIds").EnumerateArray().Select(static id => id.GetString()!)];
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(TraconTestHost host, HttpRequestMessage message, string? tenant)
    {
        if (tenant is not null)
        {
            message.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(message, TestContext.Current.CancellationToken);

        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
