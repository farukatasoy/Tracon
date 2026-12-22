namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Every member in which Tracon opens its own ambient tenant states whether the application's own tenant scope
/// (<see cref="IHostTenantScope"/>) is opened for the work it runs, and in which member that happens.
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
/// a site that drops the host scope fail. A site is a member, not a file: one file can hold a member that runs the
/// application's code and one that only writes to a store, and a host call in the first must not answer for the second.
/// The scan reads the syntax tree, so a call written in a comment or a string is not a call.
/// </para>
/// </remarks>
public sealed class HostTenantScopeSiteTests
{
    // Key: "path::Type.Member" of the member that opens AmbientTenantScope.
    // HostScopeIn: the member ("Type.Member", same file) that opens the application's scope for the work this site runs;
    // null when the site runs none of the application's code, and Reason says why.
    private static readonly Dictionary<string, (string? HostScopeIn, string Reason)> KnownSites = new(StringComparer.Ordinal)
    {
        ["src/Tracon.Core/Scheduling/JobWorkerBackgroundService.Execution.cs::JobWorkerBackgroundService.ExecuteJobAsync"] =
            ("JobWorkerBackgroundService.ExecuteJobAsync", "runs a job's handler, the agent's tools and the sub-agents it calls"),
        ["src/Tracon.Core/Scheduling/JobWorkerBackgroundService.Schedules.cs::JobWorkerBackgroundService.DispatchEvalScheduleAsync"] =
            ("JobWorkerBackgroundService.DispatchEvalScheduleAsync",
             "starts the eval run a schedule fires; the agent catalog and the definition store it reads may be the application's"),
        ["src/Tracon.AspNetCore/Security/TraconEndpointFilter.cs::TraconEndpointFilter.Proceed"] =
            ("TraconEndpointFilter.Proceed", "runs an endpoint for the tenant a cross-tenant request targets"),
        ["src/Tracon.AspNetCore/Security/TenantScopedResult.cs::TenantScopedResult.ExecuteAsync"] =
            ("TenantScopedResult.ExecuteAsync", "runs a streamed result for the tenant a cross-tenant request targets"),
        ["src/Tracon.AspNetCore/A2A/A2ACallerScope.cs::A2ACallerScope.BoundResult.ExecuteAsync"] =
            ("A2ACallerScope.BoundResult.ExecuteAsync", "runs a streamed A2A turn that outlives its caller"),
        ["src/Tracon.AspNetCore/McpServer/CatalogToolCallHandler.cs::CatalogToolCallHandler.HandleAsync"] =
            ("CatalogToolCallHandler.HandleAsync", "runs the agent of an MCP tool call, which in task mode outlives its request"),
        ["src/Tracon.Core/Voice/LiveVoiceSessionHost.cs::LiveVoiceSessionHost.PumpAsync"] =
            ("LiveVoiceSessionHost.RunDelegationAsync",
             "the pump outlives the request that created the session and starts each delegated run; the application's " +
             "scope is opened once per delegation, in the body that awaits the run"),
        ["src/Tracon.Core/Voice/LiveVoiceSessionHost.cs::LiveVoiceSessionHost.CloseCoreAsync"] =
            (null,
             "stops the delegations and writes the transcript, the session and the record to the stores; the observers it " +
             "queues read the tenant from the record, as their contract says, and no agent run starts here"),
        ["src/Tracon.Core/Scheduling/QueuedRunPlaceholder.cs::QueuedRunPlaceholder.CloseWhenJobFailsWithoutRunningAsync"] =
            (null, "closes a run row in the store; no application code runs"),
        ["src/Tracon.Core/Quotas/InterruptedRunQuotaWriter.cs::InterruptedRunQuotaWriter.RecordAsync"] =
            (null, "writes quota entries to the store"),
        ["src/Tracon.Core/Recording/RunClosure.cs::RunClosure.CountAsync"] =
            (null, "reads the closed row from the store for the agent tag of a metric; no application code runs"),
        ["src/Tracon.Core/Recording/RunReconciliationService.cs::RunReconciliationService.TryContinueAsync"] =
            (null, "closes orphaned run rows in the store"),
        ["src/Tracon.Core/Approvals/ApprovalExpirationService.cs::ApprovalExpirationService.FailRunAsync"] =
            (null, "expires approvals and closes their runs in the store"),
        ["src/Tracon.Sql.Shared/Stores/SessionChatHistoryEraser.cs::SessionChatHistoryEraser.FindConversationsAsync"] =
            (null, "erases a session's history rows"),
        ["src/Tracon.Workflows/Internal/WorkflowRequestExpirationService.cs::WorkflowRequestExpirationService.CloseRunAsync"] =
            (null, "expires workflow requests in the store"),
        ["src/Tracon.AspNetCore/McpServer/RunBackedMcpTaskStore.cs::RunBackedMcpTaskStore.SetCancelledAsync"] =
            (null, "closes the run row behind a cancelled MCP task"),
        ["src/Tracon.AspNetCore/McpServer/RunBackedMcpTaskStore.cs::RunBackedMcpTaskStore.CloseIfStillQueuedAsync"] =
            (null, "closes the run row behind an MCP task that never started"),
        ["src/Tracon.Core/Attachments/ProviderFileReaper.cs::ProviderFileReaper.CollectAsync"] =
            (null, "reads and writes the stores and asks the provider's file service to delete one copy; no agent or tool runs"),
        ["src/Tracon.Testing/RunAssertions.cs::RunAssertions.ForRunAsync"] =
            (null, "a test helper that reads one recorded run, its events and tool calls from the run stores"),
    };

    [Fact]
    public void Every_ambient_tenant_site_states_whether_it_opens_the_host_scope()
    {
        var root = RepositorySourceSnapshot.Root;

        // A cheap text filter first; the syntax tree decides what is a call.
        var calls = RepositorySourceSnapshot
            .EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Text: RepositorySourceSnapshot.ReadAllText(path)))
            .Where(static file => file.Text.Contains("AmbientTenantScope", StringComparison.Ordinal))
            .SelectMany(static file => TenantScopeCallScanner.Scan(file.Text)
                .Select(call => (Key: $"{file.Path}::{call.Member}", call.Kind)))
            .ToList();

        var ambientSites = calls
            .Where(static call => call.Kind == TenantScopeCallKind.Ambient)
            .Select(static call => call.Key)
            .ToHashSet(StringComparer.Ordinal);

        var hostMembers = calls
            .Where(static call => call.Kind == TenantScopeCallKind.Host)
            .Select(static call => call.Key)
            .ToHashSet(StringComparer.Ordinal);

        var unknown = ambientSites.Where(key => !KnownSites.ContainsKey(key)).Order(StringComparer.Ordinal).ToList();
        var gone = KnownSites.Keys.Where(key => !ambientSites.Contains(key)).Order(StringComparer.Ordinal).ToList();

        unknown.ShouldBeEmpty(
            "A new member opens AmbientTenantScope. If the work it runs can reach the application's code (a tool, a run " +
            "gate, a sink), open IHostTenantScope right after it, in the same method body, and add the member here.");
        gone.ShouldBeEmpty("A known member no longer opens AmbientTenantScope; remove it from the list.");

        var lostScope = KnownSites
            .Where(entry => entry.Value.HostScopeIn is { } member && !hostMembers.Contains($"{FileOf(entry.Key)}::{member}"))
            .Select(static entry => $"{entry.Key} (expected in {entry.Value.HostScopeIn})")
            .Order(StringComparer.Ordinal)
            .ToList();

        lostScope.ShouldBeEmpty(
            "These sites run the application's code for a tenant but the member that should open IHostTenantScope no " +
            "longer does; its tools would read no tenant there.");

        var undeclared = KnownSites
            .Where(entry => entry.Value.HostScopeIn is null && hostMembers.Contains(entry.Key))
            .Select(static entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        undeclared.ShouldBeEmpty("These sites now open IHostTenantScope; name the member that opens it and say what they run.");
    }

    [Fact]
    public void The_scan_sees_each_form_of_the_host_scope_call()
    {
        const string Source = """
            class Site
            {
                void Direct() => hostScope = hostTenantScope.Begin(tenant);
                void Conditional() => hostScope = HostScopes?.Begin(tenant);
                void Field() => hostScope = _hostScopes.Begin(tenant);
                void Guarded() => HostTenantScopeGuard.TryBegin(hostScopes, tenant, logger, path, out var scope);
                void Ambient() { using var tenant = AmbientTenantScope.Begin(tenantId); var key = AmbientTenantScope.Normalize(tenantId); }
            }
            """;

        TenantScopeCallScanner.Scan(Source).ShouldBe(
            [
                new("Site.Direct", TenantScopeCallKind.Host),
                new("Site.Conditional", TenantScopeCallKind.Host),
                new("Site.Field", TenantScopeCallKind.Host),
                new("Site.Guarded", TenantScopeCallKind.Host),
                new("Site.Ambient", TenantScopeCallKind.Ambient),
            ]);
    }

    [Fact]
    public void A_call_in_a_comment_or_a_string_is_not_a_call()
    {
        const string Source = """
            class Site
            {
                // The queued job runs in AmbientTenantScope.Begin(job.TenantId), and hostScope.Begin(tenant) opens the rest.
                /* HostScopes?.Begin(tenant); */
                /// <summary>Calls <c>AmbientTenantScope.Begin(x)</c>.</summary>
                void Quiet() => Log("AmbientTenantScope.Begin(tenant) and hostScopes.Begin(tenant)");
            }
            """;

        TenantScopeCallScanner.Scan(Source).ShouldBeEmpty();
    }

    [Fact]
    public void A_call_inside_a_lambda_or_a_local_function_belongs_to_the_member_around_it()
    {
        const string Source = """
            class Site
            {
                void Outer()
                {
                    Run(() => AmbientTenantScope.Begin(tenant));
                    Run(delegate { hostScopes.Begin(tenant); });
                    Local();

                    void Local() => HostTenantScopeGuard.TryBegin(hostScopes, tenant, logger, path, out _);
                }

                int Property => AmbientTenantScope.Begin(tenant) is null ? 0 : 1;
            }
            """;

        TenantScopeCallScanner.Scan(Source).ShouldBe(
            [
                new("Site.Outer", TenantScopeCallKind.Ambient),
                new("Site.Outer", TenantScopeCallKind.Host),
                new("Site.Outer", TenantScopeCallKind.Host),
                new("Site.Property", TenantScopeCallKind.Ambient),
            ]);
    }

    [Fact]
    public void A_nested_type_and_an_overload_get_their_own_key()
    {
        const string Source = """
            namespace Tracon;

            internal sealed class Outer
            {
                private sealed class Inner
                {
                    public void Execute() => AmbientTenantScope.Begin(tenant);
                }

                public void Write(string tenant) => AmbientTenantScope.Begin(tenant);

                public void Write(string tenant, int count) => hostScopes.Begin(tenant);

                public void Write(int tenant) => hostScopes.Begin(tenant);

                public Outer() => AmbientTenantScope.Begin(tenant);
            }
            """;

        TenantScopeCallScanner.Scan(Source).ShouldBe(
            [
                new("Outer.Inner.Execute", TenantScopeCallKind.Ambient),
                new("Outer.Write(string)", TenantScopeCallKind.Ambient),
                new("Outer.Write(string,int)", TenantScopeCallKind.Host),
                new("Outer.Write(int)", TenantScopeCallKind.Host),
                new("Outer..ctor", TenantScopeCallKind.Ambient),
            ]);
    }

    private static string FileOf(string key) => key[..key.IndexOf("::", StringComparison.Ordinal)];
}
