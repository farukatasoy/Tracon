using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Session ownership on a workflow's session: an id no session record carries, owned by the users of the root workflow runs
/// that carry it. Another user can neither delete it nor start a run under it, through any door a run comes in by.
/// </summary>
/// <remarks>
/// <para>
/// A workflow's session holds what its agent steps kept: conversation memory and session workspace files. A run started under
/// another user's workflow session would read them, so every start gate asks the same question the delete does.
/// </para>
/// <para>
/// The identity is switched per request (<see cref="SwitchableAttribution"/>): two users share one host and one store, the
/// only way to see one user's request reach the other's rows.
/// </para>
/// </remarks>
public sealed class WorkflowSessionOwnershipTests
{
    private const string Workflow = "chain";
    private const string ManagementPolicy = "workflow-session-managers";

    [Fact]
    public async Task Another_users_workflow_session_answers_404_and_its_owner_deletes_it()
    {
        await using var host = await StartAsync(out var identity);
        await WorkflowSessionSeed.RunAsync(host, "wf-a", userId: "a");

        identity.UserId = "b";

        using (var refused = await host.Client.DeleteAsync(Session("wf-a")))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, "another user's workflow session answers like one that does not exist");
        }

        identity.UserId = "a";

        using var deleted = await host.Client.DeleteAsync(Session("wf-a"));
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_workflow_session_two_users_ran_belongs_to_neither_alone()
    {
        await using var host = await StartAsync(out var identity);
        await WorkflowSessionSeed.RunAsync(host, "wf-mixed", userId: "a");
        await WorkflowSessionSeed.RunAsync(host, "wf-mixed", userId: "b");

        foreach (var user in new[] { "a", "b" })
        {
            identity.UserId = user;

            using var refused = await host.Client.DeleteAsync(Session("wf-mixed"));
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"user '{user}' would erase what the other user's runs kept");
        }
    }

    [Fact]
    public async Task A_workflow_session_of_no_user_is_refused_in_strict_mode_unless_the_caller_manages_sessions()
    {
        var satisfied = new[] { false };

        await using var host = await StartAsync(
            out var identity,
            refuseUnownedSessions: true,
            configureServices: services =>
            {
                // The delete endpoint itself asks for the Operator role, so the management policy is a policy of its own here:
                // the test flips it without closing the endpoint.
                services.Configure<TraconSessionOwnershipOptions>(static options => options.ManagementPolicy = ManagementPolicy);
                TestAuthenticationHandler.Add(services)
                    .AddAuthorizationBuilder()
                    .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => true))
                    .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireAssertion(static _ => true))
                    .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAssertion(static _ => true))
                    .AddPolicy(ManagementPolicy, policy => policy.RequireAssertion(_ => satisfied[0]));
            });

        await WorkflowSessionSeed.RunAsync(host, "wf-nobody", userId: null);
        identity.UserId = "operator";

        using (var refused = await host.Client.DeleteAsync(Session("wf-nobody")))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        // 🚨 The same policy, now satisfied: a gate that ignored the policy's result would have answered the same above.
        satisfied[0] = true;

        using var deleted = await host.Client.DeleteAsync(Session("wf-nobody"));
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_workflow_cannot_start_under_another_users_workflow_session(bool queued)
    {
        await using var host = await StartAsync(out var identity);
        await WorkflowSessionSeed.RunAsync(host, "wf-a", userId: "a");
        var before = await CountRunsAsync(host);

        identity.UserId = "b";

        using (var refused = await StartWorkflowAsync(host, "wf-a", queued))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync());
        }

        (await CountRunsAsync(host)).ShouldBe(before, "the refused start must not have written or queued a run");

        // Its owner still starts it.
        identity.UserId = "a";

        using var allowed = await StartWorkflowAsync(host, "wf-a", queued);
        allowed.IsSuccessStatusCode.ShouldBeTrue(await allowed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("openai")]
    public async Task An_agent_run_cannot_start_under_another_users_workflow_session(string door)
    {
        await using var host = await StartAsync(out var identity);
        await WorkflowSessionSeed.RunAsync(host, "wf-a", userId: "a");

        identity.UserId = "b";

        using var refused = string.Equals(door, "agent", StringComparison.Ordinal)
            ? await host.Client.PostAsJsonAsync(
                new Uri("/tracon/api/agents/writer/run", UriKind.Relative),
                new AgentRunRequest { Message = "hello", SessionId = "wf-a" })
            : await host.Client.PostAsJsonAsync(
                new Uri("/tracon/v1/responses", UriKind.Relative),
                new { model = "writer", input = "hello", conversation = "wf-a" });

        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, await refused.Content.ReadAsStringAsync());
        (await host.Services.GetRequiredService<ISessionStore>().GetAsync("wf-a"))
            .ShouldBeNull("the refused run must not have opened a session record under the workflow's id");
    }

    private static Uri Session(string sessionId) => new($"/tracon/api/sessions/{sessionId}", UriKind.Relative);

    private static async Task<int> CountRunsAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { OnlyRootRuns = false, Take = 500 })).Count;

    private static Task<HttpResponseMessage> StartWorkflowAsync(TraconTestHost host, string sessionId, bool queued)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/workflows/{Workflow}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "hello", SessionId = sessionId }),
        };

        if (queued)
        {
            request.Headers.Add("Prefer", "respond-async");
        }

        return host.Client.SendAsync(request);
    }

    private static Task<TraconTestHost> StartAsync(
        out SwitchableAttribution identity,
        bool refuseUnownedSessions = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var attribution = new SwitchableAttribution();
        identity = attribution;

        return StartCoreAsync(attribution, refuseUnownedSessions, configureServices);
    }

    private static async Task<TraconTestHost> StartCoreAsync(
        SwitchableAttribution attribution,
        bool refuseUnownedSessions,
        Action<IServiceCollection>? configureServices)
    {
        var host = await TraconTestHost.StartAsync(
            static builder => builder
                .AddAgent(TestData.Definition("writer"))
                .AddAgent(TestData.Definition("editor"))
                .UseWorkflows()
                .UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20)),
            configureServices: services =>
            {
                services.Configure<TraconSessionOwnershipOptions>(options =>
                {
                    options.Enabled = true;
                    options.RequireAuthenticatedOwner = true;
                    options.RefuseUnownedSessions = refuseUnownedSessions;
                });
                services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(attribution));
                configureServices?.Invoke(services);
            });

        attribution.UserId = "a";

        using var saved = await host.Client.PutAsJsonAsync(
            $"/tracon/api/workflows/{Workflow}",
            new WorkflowSaveRequest { Kind = WorkflowKind.Sequential, AgentNames = ["writer", "editor"] });

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        return host;
    }

    /// <summary>An identity the test changes between requests, so several users share one host and one store.</summary>
    private sealed class SwitchableAttribution : IRunAttributionContext
    {
        public string? UserId { get; set; }

        public IReadOnlyDictionary<string, string>? Labels => null;
    }
}
