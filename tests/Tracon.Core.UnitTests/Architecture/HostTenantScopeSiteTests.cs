using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Every place Tracon opens its own ambient tenant states whether the application's own tenant scope
/// (<see cref="IHostTenantScope"/>) is opened there too, and a place that says it is opens it in its own source.
/// </summary>
/// <remarks>
/// <para>
/// Tracon opens <see cref="AmbientTenantScope"/> where its work runs outside the request that asked for it, or for another
/// tenant than the request's own. Where that work runs the application's code (a tool, a run gate, a sink), the
/// application's own scope must be opened with it: an application that keeps the request's tenant on the request has no
/// tenant there otherwise, and its tool reads the rows that belong to none. The gap was found by reading code twice; each
/// path's own functional test proves the behaviour.
/// </para>
/// <para>
/// The gate makes a NEW ambient tenant site fail until someone states whether it runs the application's code, and it makes
/// a site that drops the host scope fail.
/// </para>
/// </remarks>
public sealed partial class HostTenantScopeSiteTests
{
    private const string AmbientCall = "AmbientTenantScope.Begin(";

    // true: the site runs the application's code and opens its scope.
    // false: the reason the site runs none of the application's code.
    private static readonly Dictionary<string, (bool OpensHostScope, string Reason)> KnownSites = new(StringComparer.Ordinal)
    {
        ["src/Tracon.Core/Scheduling/JobWorkerBackgroundService.Execution.cs"] =
            (true, "runs a job's handler, the agent's tools and the sub-agents it calls"),
        ["src/Tracon.AspNetCore/Security/TraconEndpointFilter.cs"] =
            (true, "runs an endpoint for the tenant a cross-tenant request targets"),
        ["src/Tracon.AspNetCore/Security/TenantScopedResult.cs"] =
            (true, "runs a streamed result for the tenant a cross-tenant request targets"),
        ["src/Tracon.AspNetCore/A2A/A2ACallerScope.cs"] =
            (true, "runs a streamed A2A turn that outlives its caller"),
        ["src/Tracon.AspNetCore/McpServer/CatalogToolCallHandler.cs"] =
            (true, "runs the agent of an MCP tool call, which in task mode outlives its request"),
        ["src/Tracon.Core/Voice/LiveVoiceSessionHost.cs"] =
            (true, "runs each delegated run of a live voice session, long after the request that created it"),
        ["src/Tracon.Core/Scheduling/QueuedRunPlaceholder.cs"] =
            (false, "closes a run row in the store; no application code runs"),
        ["src/Tracon.Core/Quotas/InterruptedRunQuotaWriter.cs"] =
            (false, "writes quota entries to the store"),
        ["src/Tracon.Core/Recording/RunReconciliationService.cs"] =
            (false, "closes orphaned run rows in the store"),
        ["src/Tracon.Core/Approvals/ApprovalExpirationService.cs"] =
            (false, "expires approvals and closes their runs in the store"),
        ["src/Tracon.Sql.Shared/Stores/SessionChatHistoryEraser.cs"] =
            (false, "erases a session's history rows"),
        ["src/Tracon.Workflows/Internal/WorkflowRequestExpirationService.cs"] =
            (false, "expires workflow requests in the store"),
        ["src/Tracon.AspNetCore/McpServer/RunBackedMcpTaskStore.cs"] =
            (false, "reads and closes the run row behind an MCP task"),
    };

    [Fact]
    public void Every_ambient_tenant_site_states_whether_it_opens_the_host_scope()
    {
        var root = FindRepositoryRoot();

        var actual = RepositorySourceSnapshot
            .EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path: path, Text: RepositorySourceSnapshot.ReadAllText(path)))
            .Where(file => CodeLines(file.Text).Any(line => line.Contains(AmbientCall, StringComparison.Ordinal)))
            .ToDictionary(
                file => Path.GetRelativePath(root, file.Path).Replace('\\', '/'),
                file => file.Text,
                StringComparer.Ordinal);

        var unknown = actual.Keys.Where(path => !KnownSites.ContainsKey(path)).Order(StringComparer.Ordinal).ToList();
        var gone = KnownSites.Keys.Where(path => !actual.ContainsKey(path)).Order(StringComparer.Ordinal).ToList();

        unknown.ShouldBeEmpty(
            "A new place opens AmbientTenantScope. If the work it runs can reach the application's code (a tool, a run " +
            "gate, a sink), open IHostTenantScope right after it, in the same method body, and add the file here.");
        gone.ShouldBeEmpty("A known site no longer opens AmbientTenantScope; remove it from the list.");

        var lostScope = KnownSites
            .Where(entry => entry.Value.OpensHostScope && actual.TryGetValue(entry.Key, out var text) && !HostScopeCall().IsMatch(text))
            .Select(entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        lostScope.ShouldBeEmpty(
            "These sites run the application's code for a tenant but no longer open IHostTenantScope; its tools would read " +
            "no tenant there.");

        var undeclared = KnownSites
            .Where(entry => !entry.Value.OpensHostScope && actual.TryGetValue(entry.Key, out var text) && HostScopeCall().IsMatch(text))
            .Select(entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        undeclared.ShouldBeEmpty("These sites now open IHostTenantScope; mark them as opening it and say what they run.");
    }

    [Fact]
    public void The_scan_sees_each_form_of_the_host_scope_call()
    {
        HostScopeCall().IsMatch("hostScope = hostTenantScope.Begin(tenant);").ShouldBeTrue();
        HostScopeCall().IsMatch("hostScope = HostScopes?.Begin(tenant);").ShouldBeTrue();
        HostScopeCall().IsMatch("HostTenantScopeGuard.TryBegin(hostScopes, tenant, logger, path, out var scope)").ShouldBeTrue();
        HostScopeCall().IsMatch("using var tenant = AmbientTenantScope.Begin(tenantId);").ShouldBeFalse();
    }

    private static IEnumerable<string> CodeLines(string text)
        => text.Split('\n').Where(static line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));

    [GeneratedRegex(
        @"\b(?:HostTenantScopeGuard\.TryBegin|[hH]ost\w*Scopes?\??\.Begin)\(",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex HostScopeCall();

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                $"Repository root not found. Searched upwards from '{AppContext.BaseDirectory}' for Tracon.slnx.");
    }
}
