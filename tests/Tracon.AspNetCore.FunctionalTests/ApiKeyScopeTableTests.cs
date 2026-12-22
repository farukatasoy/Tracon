using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The scope table of the compatibility page says what each API-key scope opens, and the endpoints decide it. A group of
/// endpoints that a row does not name is authority an operator grants without being told.
/// </summary>
/// <remarks>
/// <para>
/// The table was written by hand and the endpoints moved on: <c>SecurityAdmin</c> opened a tenant's tool policy, its provider
/// keys, its egress policy and the erasure of a data subject, and the row named none of them.
/// </para>
/// <para>
/// The unit is the first part of the route after <c>/api/</c>, with the second for the tenant's own settings, because one row
/// cannot list every route. Each pair of a scope and a group has the words the row must use for it; a new pair fails until
/// both the row and this list name it.
/// </para>
/// </remarks>
public sealed class ApiKeyScopeTableTests
{
    private const string Page = "docs-site/src/content/docs/reference/compatibility.md";

    private static readonly Dictionary<(ApiKeyScope Scope, string Group), string> Words = new()
    {
        [(ApiKeyScope.RunsRead, "runs")] = "Runs with",
        [(ApiKeyScope.RunsRead, "stats")] = "statistics",
        [(ApiKeyScope.RunsRead, "tools")] = "tool calls",
        [(ApiKeyScope.RunsRead, "approvals")] = "approvals",
        [(ApiKeyScope.RunsRead, "jobs")] = "jobs",
        [(ApiKeyScope.RunsRead, "sessions")] = "sessions",
        [(ApiKeyScope.RunsRead, "attachments")] = "attachments",
        [(ApiKeyScope.RunsRead, "v1")] = "conversations",
        [(ApiKeyScope.RunsRead, "voice")] = "voice sessions",
        [(ApiKeyScope.RunsRead, "workflows")] = "workflow runs",
        [(ApiKeyScope.RunsRead, "agents")] = "cost estimate",
        [(ApiKeyScope.RunsWrite, "runs")] = "cancelling and replaying a run",
        [(ApiKeyScope.RunsWrite, "agents")] = "an agent",
        [(ApiKeyScope.RunsWrite, "workflows")] = "a workflow",
        [(ApiKeyScope.RunsWrite, "evals")] = "an evaluation",
        [(ApiKeyScope.RunsWrite, "schedules")] = "from a schedule",
        [(ApiKeyScope.RunsWrite, "approvals")] = "deciding approvals",
        [(ApiKeyScope.RunsWrite, "jobs")] = "cancelling a job",
        [(ApiKeyScope.RunsWrite, "stats")] = "Starting",
        [(ApiKeyScope.RunsWrite, "sessions")] = "deleting sessions",
        [(ApiKeyScope.RunsWrite, "attachments")] = "attachments",
        [(ApiKeyScope.RunsWrite, "v1")] = "OpenAI-compatible",
        [(ApiKeyScope.RunsWrite, "voice")] = "speech",
        [(ApiKeyScope.AgentsRead, "agents")] = "Agent",
        [(ApiKeyScope.AgentsRead, "skills")] = "skill",
        [(ApiKeyScope.AgentsRead, "tools")] = "tool",
        [(ApiKeyScope.AgentsRead, "models")] = "model",
        [(ApiKeyScope.AgentsRead, "voice")] = "voice",
        [(ApiKeyScope.AgentsRead, "mcp-servers")] = "MCP server",
        [(ApiKeyScope.AgentsRead, "agent-extensions")] = "agent-extension",
        [(ApiKeyScope.AgentsRead, "loop-criteria")] = "loop-criterion",
        [(ApiKeyScope.AgentsRead, "definitions")] = "exporting definitions",
        [(ApiKeyScope.AgentsAdmin, "agents")] = "Agent",
        [(ApiKeyScope.AgentsAdmin, "skills")] = "skill",
        [(ApiKeyScope.AgentsAdmin, "mcp-servers")] = "MCP server",
        [(ApiKeyScope.AgentsAdmin, "definitions")] = "importing definitions",
        [(ApiKeyScope.KnowledgeRead, "knowledge")] = "Knowledge",
        [(ApiKeyScope.KnowledgeAdmin, "knowledge")] = "Knowledge",
        [(ApiKeyScope.WorkflowsRead, "workflows")] = "Workflow",
        [(ApiKeyScope.WorkflowsAdmin, "workflows")] = "Workflow",
        [(ApiKeyScope.EvalsRead, "evals")] = "Eval suites",
        [(ApiKeyScope.EvalsRead, "evaluation")] = "/evaluation",
        [(ApiKeyScope.EvalsAdmin, "evals")] = "Eval suite",
        [(ApiKeyScope.ExperimentsRead, "experiments")] = "Experiments",
        [(ApiKeyScope.ExperimentsAdmin, "experiments")] = "Experiment",
        [(ApiKeyScope.PlatformRead, "tenants/quotas")] = "Tenant quota",
        [(ApiKeyScope.PlatformRead, "quotas")] = "quota",
        [(ApiKeyScope.PlatformRead, "retention")] = "retention",
        [(ApiKeyScope.PlatformRead, "schedules")] = "schedule",
        [(ApiKeyScope.PlatformRead, "triggers")] = "trigger",
        [(ApiKeyScope.PlatformRead, "webhooks")] = "webhook",
        [(ApiKeyScope.PlatformRead, "diagnostics")] = "diagnostics",
        [(ApiKeyScope.PlatformRead, "models")] = "model-",
        [(ApiKeyScope.PlatformRead, "voice")] = "voice-provider health",
        [(ApiKeyScope.PlatformAdmin, "tenants")] = "Tenant",
        [(ApiKeyScope.PlatformAdmin, "tenants/directory")] = "Tenant",
        [(ApiKeyScope.PlatformAdmin, "tenants/quotas")] = "quota",
        [(ApiKeyScope.PlatformAdmin, "quotas")] = "quota",
        [(ApiKeyScope.PlatformAdmin, "retention")] = "retention",
        [(ApiKeyScope.PlatformAdmin, "schedules")] = "schedule",
        [(ApiKeyScope.PlatformAdmin, "triggers")] = "trigger",
        [(ApiKeyScope.PlatformAdmin, "webhooks")] = "webhook",
        [(ApiKeyScope.SecurityAdmin, "api-keys")] = "API keys",
        [(ApiKeyScope.SecurityAdmin, "skill-script-grants")] = "skill-script grants",
        [(ApiKeyScope.SecurityAdmin, "mcp-servers")] = "OAuth start",
        [(ApiKeyScope.SecurityAdmin, "tenants/tools")] = "tool policy",
        [(ApiKeyScope.SecurityAdmin, "tenants/providers")] = "provider keys",
        [(ApiKeyScope.SecurityAdmin, "tenants/egress")] = "egress policy",
        [(ApiKeyScope.SecurityAdmin, "approvals")] = "approval rules",
        [(ApiKeyScope.SecurityAdmin, "data-subjects")] = "data subject",
        [(ApiKeyScope.AuditRead, "audit")] = "Audit-trail",
    };

    [Fact]
    public async Task Every_group_of_endpoints_a_scope_opens_is_in_the_scopes_row()
    {
        var voice = new StubVoiceProvider();

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder => builder.UseVoiceConversation(),
            configureEndpoints: static options => options.EnableDiagnosticsEndpoint = true,
            configureServices: services =>
            {
                services.AddSingleton<ISpeechTranscriber>(voice);
                services.AddSingleton<ISpeechSynthesizer>(voice);
            });

        var opened = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(static endpoint => endpoint.Metadata.GetOrderedMetadata<ApiKeyScopeRequirement>()
                .Select(requirement => (requirement.Scope, Group: GroupOf(endpoint.RoutePattern.RawText!))))
            .ToHashSet();
        opened.Count.ShouldBeGreaterThan(50, "a scan that finds nothing would pass for the wrong reason");

        var rows = Rows();
        var problems = new List<string>();

        foreach (var (scope, group) in opened)
        {
            if (!Words.TryGetValue((scope, group), out var words))
            {
                problems.Add($"{scope} opens '{group}': name it in the scope's row of {Page}, then add the words here.");
            }
            else if (!rows[scope].Contains(words, StringComparison.Ordinal))
            {
                problems.Add($"The row of {scope} in {Page} does not say '{words}', which stands for '{group}'.");
            }
        }

        problems.AddRange(Words.Keys.Where(pair => !opened.Contains(pair)).Select(static pair => $"{pair.Scope} no longer opens '{pair.Group}': remove it from the row and from this list."));
        problems.ShouldBeEmpty();
    }

    [Fact]
    public void Every_scope_has_a_row_and_every_row_a_scope()
        => Rows().Keys.ShouldBe(Enum.GetValues<ApiKeyScope>(), ignoreOrder: true);

    private static string GroupOf(string route)
    {
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(static part => part is not ("api" or "v1"))
            .Where(static part => part[0] != '{' && part is not "api")
            .ToArray();

        return parts is ["tenants", var own, ..] ? $"tenants/{own}" : parts[0];
    }

    private static Dictionary<ApiKeyScope, string> Rows()
    {
        var lines = File.ReadAllLines(Path.Combine(RepositoryRoot(), Page));
        var start = Array.FindIndex(lines, static line => line.StartsWith("| Scope | Opens |", StringComparison.Ordinal));
        start.ShouldBeGreaterThan(0);

        return lines.Skip(start + 2)
            .TakeWhile(static line => line.StartsWith('|'))
            .Select(static line => line.Split('|', 3))
            .ToDictionary(static cells => Enum.Parse<ApiKeyScope>(cells[1].Trim().Trim('`')), static cells => cells[2]);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("The repository root was not found above the test output.");
    }
}
