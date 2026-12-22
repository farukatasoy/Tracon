using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Startup checks that the MCP and A2A external surfaces share.
/// </summary>
/// <remarks>
/// Both apply the no-surprises rule: an explicit failure instead of an external
/// surface that silently half works. <see cref="EnsureRemoteAccessNotCombined"/> runs at
/// the moment of the <c>MapTraconMcpServer</c>/<c>MapTraconA2A</c> call (endpoint
/// mapping, BEFORE <c>app.Run()</c>) and DOES read the key store: proving that a key with
/// the <c>external:invoke</c> scope exists is the whole check. It therefore has to survive
/// a store that cannot answer yet — on a never-migrated schema the query fails with the
/// provider's own "no such table", and a raw provider exception at that point tells the
/// operator nothing about which rule stopped the host. It is treated as "no key can be
/// proven", which is the fail-closed answer and the one this guard already gives.
/// The approval guard
/// (<see cref="EnsureNoApprovalRequiredTools"/>) also touches the database, and runs from
/// <c>McpApprovalGuardFilter</c>/<c>A2AApprovalGuardFilter</c> inside a Task that STARTS at
/// endpoint mapping time but waits in the background until the schema is ready — this
/// prevents a crash with "no such table" on an empty database.
/// This Task is awaited BEFORE every request; no request can get ahead of the check.
/// </remarks>
internal static class ExternalSurfaceGuard
{
    private static readonly TimeSpan MaxCatalogListDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reads the catalog, retrying until the application shuts down, because the schema may
    /// not be queryable yet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// with <c>AutoApplyMigrations=false</c>,
    /// <see cref="SchemaReadyGate.MarkReady"/> is called without proving that the schema is
    /// REALLY queryable (preparing the schema is the responsibility of the consumer — see
    /// the note on <see cref="SchemaReadyGate.MarkReady"/> itself). An external migration
    /// step that creates the schema may not have finished when the application starts, and
    /// it may never run during the lifetime of the application (the operator can choose to
    /// apply the migration by hand, later). Such a store failure must NOT stop the run
    /// IMMEDIATELY ("a store failure does not interrupt the run") — the contract of
    /// the persistence layer asks for the same: the application stays up and <c>/health</c>
    /// reports <c>Unhealthy</c>. The bound is therefore not a retry COUNT, only the
    /// <see cref="IHostApplicationLifetime.ApplicationStopping"/> token of
    /// <paramref name="lifetime"/> — if the schema is never prepared, only requests that
    /// arrive at the externally exposed A2A/MCP surface wait on this Task (until the
    /// application shuts down); the rest of the application (agent CRUD, the health
    /// endpoint, and so on) stays usable right away and is NEVER stopped with
    /// <see cref="IHostApplicationLifetime.StopApplication"/>.
    /// </para>
    /// </remarks>
    /// <param name="catalog">The catalog to query.</param>
    /// <param name="lifetime">The application lifetime — the retry interval and the cancellation are read from it.</param>
    /// <param name="logger">The logger that records intermediate attempts as warnings.</param>
    /// <param name="protocol">The external surface name that appears in the log message (<c>"A2A"</c>/<c>"MCP"</c>).</param>
    /// <param name="timeProvider">The clock the pause between two attempts runs on; the system clock when omitted.</param>
    /// <returns>The catalog descriptors.</returns>
    public static async Task<IReadOnlyList<AgentDescriptor>> ListCatalogWithRetryAsync(
        IAgentCatalog catalog,
        IHostApplicationLifetime lifetime,
        ILogger logger,
        string protocol,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);

        var clock = timeProvider ?? TimeProvider.System;
        var delay = TimeSpan.FromMilliseconds(200);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await catalog.ListAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            catch (Exception ex) when (OperationCancellation.IsFailure(ex, lifetime.ApplicationStopping))
            {
                logger.LogWarning(
                    ex,
                    "The catalog query for the {Protocol} external surface check failed on attempt " +
                    "{Attempt}; the schema may not be queryable yet (with AutoApplyMigrations=false " +
                    "an external migration step may still be pending). Retrying in " +
                    "{DelayMilliseconds} ms; the rest of the application stays operational.",
                    protocol,
                    attempt,
                    delay.TotalMilliseconds);

                await Task.Delay(delay, clock, lifetime.ApplicationStopping).ConfigureAwait(false);

                var next = delay * 2;
                delay = next < MaxCatalogListDelay ? next : MaxCatalogListDelay;
            }
        }
    }

    /// <summary>Determines whether an agent is on the allow list.</summary>
    /// <param name="agentName">The agent name to check.</param>
    /// <param name="exposedAgents">The allow list.</param>
    /// <param name="exposeAll">Whether every agent is exposed.</param>
    /// <returns><see langword="true"/> when the agent is exposed.</returns>
    public static bool IsExposed(string agentName, ICollection<string> exposedAgents, bool exposeAll)
        => exposeAll || exposedAgents.Contains(agentName, StringComparer.Ordinal);

    /// <summary>
    /// Prevents an external surface from being exposed while <c>AllowRemoteAccess</c> is on
    /// and the system holds no valid key with the
    /// <see cref="ApiKeyScope.ExternalInvoke"/> scope.
    /// </summary>
    /// <param name="allowRemoteAccess">The <see cref="TraconEndpointOptions.AllowRemoteAccess"/> value.</param>
    /// <param name="protocol">The name of the external surface being exposed.</param>
    /// <param name="apiKeyStore">The key store.</param>
    /// <exception cref="InvalidOperationException">
    /// When it is called while remote access is on and no valid <c>external:invoke</c> key
    /// exists — or cannot be proven to exist because the key store did not answer.
    /// </exception>
    /// <remarks>
    /// <para>
    /// An API key makes the lock CONDITIONAL, it does not REMOVE it:
    /// a single static bearer token is not enough to protect an agent surface exposed beyond
    /// loopback, but a per-tenant API key with the <c>external:invoke</c> scope is.
    /// </para>
    /// <para>
    /// The synchronous call is DELIBERATE: this check runs once at startup, outside
    /// request processing (the same rationale as
    /// <see cref="TraconMcpServerExtensions.MapTraconMcpServer"/>).
    /// </para>
    /// </remarks>
    public static void EnsureRemoteAccessNotCombined(bool allowRemoteAccess, string protocol, IApiKeyStore apiKeyStore)
    {
        ArgumentNullException.ThrowIfNull(apiKeyStore);

        if (!allowRemoteAccess)
        {
            return;
        }

        bool hasExternalInvokeKey;
        Exception? storeFailure = null;

        try
        {
            hasExternalInvokeKey = apiKeyStore
                .HasActiveScopeAsync(ApiKeyScope.ExternalInvoke)
                .AsTask()
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception exception) when (StoreFailure.Is(exception))
        {
            // A store that cannot answer cannot prove a key exists, so the guard
            // reaches its own conclusion rather than letting the provider's
            // exception out: that exception names a missing table, not the rule
            // that stopped the host, and the operator reads it at startup with no
            // other context. Fail-closed is also the only safe direction here —
            // opening an external agent surface on the strength of a failed
            // lookup is exactly what this guard exists to prevent.
            hasExternalInvokeKey = false;
            storeFailure = exception;
        }

        if (hasExternalInvokeKey)
        {
            return;
        }

        var reason = storeFailure is null
            ? "the system holds no API key with the 'external:invoke' scope that is neither expired nor revoked"
            : "the API key store could not be read, so no key with the 'external:invoke' scope can be proven to " +
              "exist. A schema that has not been migrated yet reads this way; apply the migrations, then start again";

        throw new InvalidOperationException(
            $"{protocol} cannot be exposed while AllowRemoteAccess is on: {reason}. A " +
            "single static bearer token is not enough to protect an agent surface exposed " +
            "beyond loopback. Create a key with the 'external:invoke' scope through " +
            "'POST /api/api-keys'.",
            storeFailure);
    }

    /// <summary>
    /// Verifies that none of the agents to be exposed carries a tool that requires approval,
    /// and that none uses skills whose read tools ask for approval, or has a session workspace that can
    /// change a file or asks for approval to read one.
    /// </summary>
    /// <param name="descriptors">The agent descriptors in the catalog.</param>
    /// <param name="exposedAgents">The allow list.</param>
    /// <param name="exposeAll">Whether every agent is exposed.</param>
    /// <param name="toolRegistry">The tool registry that carries the approval flag.</param>
    /// <param name="protocol">The name of the external surface being exposed.</param>
    /// <exception cref="InvalidOperationException">
    /// When an exposed agent carries a tool that requires approval, uses skills without
    /// <see cref="SkillSettings.DisableReadApproval"/>, or has a session workspace that is not
    /// <see cref="WorkspaceSettings.ReadOnly"/> with <see cref="WorkspaceSettings.DisableReadApproval"/>.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Enforces the same boundary at startup: an external caller is not a human and
    /// cannot answer an approval request. Running silently without approval is unacceptable.
    /// </para>
    /// <para>
    /// The skill tools are not in the tool registry: Microsoft Agent Framework adds them when it
    /// builds the agent, and wraps all three for approval. The check reads the definition's own
    /// setting instead. It does not count <c>run_skill_script</c>: every agent with a skill is
    /// offered it, so counting it would refuse every such agent. A model that calls it anyway ends
    /// the run at run time (<c>approval_unanswerable</c>) unless a standing approval rule covers it;
    /// this check is a start-up check, and the run-time refusal is the boundary.
    /// </para>
    /// <para>
    /// The file tools of a session workspace are not in the tool registry either. The tools that change a
    /// file always ask for approval, so only a workspace that cannot change a file can be exposed, and
    /// only when its read tools do not ask either. A run with no session has no workspace at all, but an
    /// A2A conversation has a session, so the check does not rely on that.
    /// </para>
    /// <para>
    /// The catalog is read once, when the host starts, with no request in scope. An agent saved
    /// later, and an agent that a callable agent reaches, is not checked.
    /// </para>
    /// </remarks>
    public static void EnsureNoApprovalRequiredTools(
        IReadOnlyList<AgentDescriptor> descriptors,
        ICollection<string> exposedAgents,
        bool exposeAll,
        IToolRegistry toolRegistry,
        string protocol)
    {
        var approvalRequiredToolNames = toolRegistry.List()
            .Where(static tool => tool.RequiresApproval)
            .Select(static tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var descriptor in descriptors)
        {
            if (!IsExposed(descriptor.Name, exposedAgents, exposeAll))
            {
                continue;
            }

            var offending = descriptor.ToolNames.Where(approvalRequiredToolNames.Contains).ToList();

            if (offending.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The '{descriptor.Name}' agent cannot be exposed over {protocol}: the " +
                    $"'{string.Join(", ", offending)}' tools ask for user approval. An external " +
                    "caller is not a human and cannot answer an approval request. Remove this " +
                    "agent from the allow list, or limit it to tools that need no approval.");
            }

            if (descriptor.McpSkills.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The '{descriptor.Name}' agent cannot be exposed over {protocol}: it uses skills of an MCP " +
                    "server, and the load_skill and read_skill_resource tools ask for user approval. An external " +
                    "caller is not a human and cannot answer an approval request. A remote skill's read approval " +
                    "cannot be turned off; remove " +
                    $"{nameof(AgentDefinition.McpSkills)} from the definition, or remove this agent from the allow list.");
            }

            if (descriptor.SkillNames.Count > 0 && descriptor.Skills is not { DisableReadApproval: true })
            {
                throw new InvalidOperationException(
                    $"The '{descriptor.Name}' agent cannot be exposed over {protocol}: it uses skills, " +
                    "and the load_skill and read_skill_resource tools ask for user approval. An external " +
                    "caller is not a human and cannot answer an approval request. Set " +
                    $"{nameof(AgentDefinition.Skills)}.{nameof(SkillSettings.DisableReadApproval)} on the " +
                    "definition, or remove the skills, or remove this agent from the allow list.");
            }

            if (descriptor.Workspace is { Enabled: true } workspace && !(workspace.ReadOnly && workspace.DisableReadApproval))
            {
                throw new InvalidOperationException(
                    $"The '{descriptor.Name}' agent cannot be exposed over {protocol}: it has a session workspace, " +
                    "and its file tools ask for user approval (the tools that change a file always do). An external " +
                    "caller is not a human and cannot answer an approval request. Set " +
                    $"{nameof(AgentDefinition.Workspace)}.{nameof(WorkspaceSettings.ReadOnly)} and " +
                    $"{nameof(AgentDefinition.Workspace)}.{nameof(WorkspaceSettings.DisableReadApproval)} on the " +
                    "definition, or turn the workspace off, or remove this agent from the allow list.");
            }
        }
    }
}
