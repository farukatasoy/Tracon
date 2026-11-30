using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tracon;

/// <summary>
/// Turns a <c>tools/call</c> request into an actual run of an agent in the catalog.
/// </summary>
/// <remarks>
/// <para>
/// The agent is resolved with <see cref="IAgentCatalog.ResolveAsync(string, AgentResolveOptions?, CancellationToken)"/>;
/// the returned agent is already wrapped with <c>RunRecordingAgent</c>, so this
/// call produces a normal <c>runs</c> row and normal quota consumption — a
/// second recording path is NOT written.
/// </para>
/// <para>
/// The call always starts as a NEW root run, with <see cref="TraconRunOptions.Depth"/>
/// 0. <c>ChildAgentInvoker</c> is NOT used here: it models one agent calling
/// ANOTHER agent and expects an ambient parent scope; an external caller has
/// no such scope.
/// </para>
/// </remarks>
internal static class CatalogToolCallHandler
{
    /// <summary>What the host scope is opened for, as its log names it.</summary>
    private const string McpToolCallPath = "an MCP tool call";

    /// <summary>Handles a <c>tools/call</c> request.</summary>
    /// <param name="request">Request context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The agent's response, or a legible error result.</returns>
    public static async ValueTask<CallToolResult> HandleAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var services = CatalogToolListHandler.RequireServices(request);
        var options = services.GetRequiredService<IOptionsMonitor<TraconMcpServerOptions>>().CurrentValue;

        // 🚨 A task-mode call runs on a background Task.Run the SDK schedules
        // off the app's ROOT provider — no HttpContext, so the HTTP-based
        // ITenantContext falls back to the default tenant instead of the
        // caller's. Same shape as JobWorkerBackgroundService wrapping each
        // queued job in AmbientTenantScope.Begin(job.TenantId): the tenant
        // the ORIGINAL inbound request resolved is threaded through
        // McpTaskRunAmbient (captured before the SDK ever detaches from that
        // request) and re-asserted here. A real HttpContext (the synchronous
        // path) resolves correctly on its own and takes precedence over this
        // — see AmbientTenantScope's own contract — so this is a no-op there.
        using var tenantScope = McpTaskRunAmbient.Current is { } provisioning
            ? AmbientTenantScope.Begin(provisioning.TenantId)
            : null;

        // 🚨 The application's own tenant scope is opened right after Tracon's, in this body, for the same reason: a
        // task-mode call outlives its request, and an application that keeps the request's tenant on the request has no
        // tenant there for the agent's tools. Opened on every call (a synchronous one nests inside the scope the
        // application's own middleware opened for the same tenant), so one rule holds wherever Tracon opens its ambient
        // tenant. A tenant outside the alphabet is not passed on: it is the tenant context's defect to report, as on A2A.
        ILogger? hostScopeLogger = null;
        IDisposable? hostScope = null;

        if (McpTaskRunAmbient.Current is { } hostProvisioning
            && AmbientTenantScope.TryNormalize(hostProvisioning.TenantId, out var hostTenant)
            && services.GetService<IHostTenantScope>() is { } hostScopes)
        {
            hostScopeLogger = HostTenantScopeGuard.Logger(services);

            if (!HostTenantScopeGuard.TryBegin(hostScopes, hostTenant, hostScopeLogger, McpToolCallPath, out hostScope))
            {
                // Nothing has run: the agent is not resolved and the model is not called. The exception is logged.
                return Error("The application's tenant scope could not be opened for this call.");
            }
        }

        try
        {
            return await HandleInScopeAsync(request, services, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            HostTenantScopeGuard.Dispose(hostScope, hostScopeLogger, McpToolCallPath);
        }
    }

    private static async ValueTask<CallToolResult> HandleInScopeAsync(
        RequestContext<CallToolRequestParams> request,
        IServiceProvider services,
        TraconMcpServerOptions options,
        CancellationToken cancellationToken)
    {
        // 🚨 A tools/call starts a run in this process; it is refused while the
        // process drains, before anything else. The refusal is the same
        // legible error result every other refusal here is.
        if (services.GetRequiredService<ITraconDrainState>().IsDraining)
        {
            return Error(DrainGate.Detail);
        }

        var toolName = request.Params?.Name;

        if (string.IsNullOrEmpty(toolName) ||
            !ExternalAgentToolNaming.TryParseAgentName(options.ToolNamePrefix, toolName, out var agentName) ||
            !ExternalSurfaceGuard.IsExposed(agentName, options.ExposedAgents, options.ExposeAllAgents))
        {
            return Error($"'{toolName}' is not a known Tracon agent tool.");
        }

        var message = ExtractMessage(request.Params);

        if (string.IsNullOrWhiteSpace(message))
        {
            return Error("'message' argument cannot be empty.");
        }

        var catalog = services.GetRequiredService<IAgentCatalog>();
        AIAgent? agent;

        try
        {
            agent = await catalog.ResolveAsync(agentName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex) when (UncompilableAgentCall.Matches(ex))
        {
            // 🚨 Not SafeErrorText.ForPersistence: it keeps the message of a Tracon exception, and this one names the
            // configuration key a tenant's operator mis-typed.
            return Error(UncompilableAgentCall.Describe(
                ex, agentName, "mcp", services.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.McpServer")));
        }

        if (agent is null)
        {
            return Error($"There is no agent named '{agentName}' in the catalog.");
        }

        // An MCP tool call carries only a message, no parameter values.
        if (agent.GetService<UnboundParameterGuard>() is { RequiresValues: true } unbound)
        {
            return Error(unbound.Failure().Message);
        }

        var runOptions = new TraconRunOptions
        {
            // Reuses the id Tracon's task-provisioning filter already
            // minted for this call when one is flowing — task
            // mode needs the run id fixed BEFORE this handler runs, since
            // RunBackedMcpTaskStore already promised it as the MCP task id.
            // Falls back to a fresh id so this handler still works when
            // called directly (tests) or outside that pipeline.
            RunId = McpTaskRunAmbient.Current?.RunId ?? TraconId.NewId(),
            Budget = new AgentRunBudget
            {
                MaxDepth = options.Budget.MaxDepth,
                MaxTotalTokens = options.Budget.MaxTotalTokens,
                MaxTotalRuns = options.Budget.MaxTotalRuns,
            },
        };

        AgentResponse response;

        try
        {
            response = await agent
                .RunAsync([new ChatMessage(ChatRole.User, message)], null, runOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            services.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Tracon.McpServer")
                .LogError(ex, "MCP tool call for agent '{AgentName}' failed. (ref: {CorrelationId})", agentName, correlationId);

            return Error($"'{agentName}' could not be run: {SafeErrorText.ForPersistence(ex, correlationId)}");
        }

        // Defense layer: the startup check (ExternalSurfaceGuard) already
        // prevents exposing an agent carrying a tool that requires approval,
        // but the definition can be updated AFTERWARD to add an approval-
        // requiring tool (dynamic catalog). This is the runtime enforcement of
        // the same boundary.
        if (ChildRunApproval.Describe(response.Messages) is { } pending)
        {
            // The run closed AwaitingApproval, and nobody can answer it; it is
            // closed as Failed so it does not wait forever. A task poller on another
            // instance still sees the refusal below (McpTaskStatusMapping).
            await SessionlessApprovalRun.CloseAsFailedAsync(
                services.GetService<RunClosure>(),
                runOptions.RunId!.Value,
                services.GetRequiredService<ITenantContext>().TenantId,
                services.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.McpServer"),
                CancellationToken.None,
                SessionlessApprovalRun.ExternalMessage).ConfigureAwait(false);

            return Error(
                $"Agent '{agentName}' could not complete: tool '{pending}' requires user approval. " +
                "An externally-invoked agent cannot respond to an approval request.");
        }

        await ExternalCallAudit.WriteAsync(services, "mcp", agentName, runOptions.RunId!.Value, cancellationToken)
            .ConfigureAwait(false);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = response.Text }],
        };
    }

    private static string? ExtractMessage(CallToolRequestParams? parameters)
        => parameters?.Arguments is { } arguments &&
           arguments.TryGetValue("message", out var value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Builds the legible error result every refusal on this surface answers with.</summary>
    /// <param name="message">The one line of text the caller reads.</param>
    /// <returns>A tool result with <c>isError</c> set.</returns>
    internal static CallToolResult Error(string message)
        => new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }],
        };
}
