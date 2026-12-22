using System.Runtime.CompilerServices;
using System.Text.Json;
using A2A;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// A lazy <see cref="AIAgent"/> wrapper for connecting a catalog agent to the
/// A2A server.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddA2AServer(services, AIAgent agent, ...)</c> requires an OBJECT
/// INSTANCE, and this call must be made BEFORE the <see cref="IServiceProvider"/>
/// is built (<c>Build</c>, inside <c>UseA2A</c>) — but the
/// real catalog agent can only be resolved through a built container. This
/// class reconciles the two timings with the same "lazy resolution" pattern
/// used by <see cref="CallableAgentResolver"/>: <see cref="AttachServices"/> is
/// called ONCE by <c>MapTraconA2A()</c> (after the application is
/// <c>Build()</c>-ed), while the actual resolution happens on EVERY call.
/// </para>
/// <para>
/// DIFFERS from <see cref="ChildAgentInvoker"/>: that models one agent calling
/// ANOTHER agent and expects an ambient PARENT scope (depth, budget, tenant).
/// This class ALWAYS starts a new ROOT run — an external caller has no such
/// parent scope.
/// </para>
/// </remarks>
internal sealed class ExternalAgentProxy : AIAgent
{
    private readonly string _agentName;
    private IServiceProvider? _services;

    /// <summary>Creates a new lazily-resolved proxy.</summary>
    /// <param name="agentName">Name of the target agent in the catalog.</param>
    public ExternalAgentProxy(string agentName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);

        _agentName = agentName;
    }

    /// <inheritdoc />
    public override string Name => _agentName;

    /// <summary>
    /// Budget template copied for each call. The object itself is NOT shared;
    /// each <c>RunCoreAsync</c> call produces its own <see cref="AgentRunBudget"/>
    /// instance.
    /// </summary>
    public AgentRunBudget BudgetTemplate { get; set; } = new() { MaxDepth = 1 };

    /// <summary>
    /// Attaches the root service provider after the application is <c>Build()</c>-ed.
    /// </summary>
    /// <param name="services">The application's service provider.</param>
    /// <remarks>
    /// Called ONCE per agent by <c>MapTraconA2A()</c>. There is no call path
    /// before this point because the A2A server has not yet been connected to
    /// HTTP.
    /// </remarks>
    internal void AttachServices(IServiceProvider services) => _services = services;

    /// <inheritdoc />
    protected override async ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAsync(cancellationToken).ConfigureAwait(false);

        return await agent.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAsync(cancellationToken).ConfigureAwait(false);

        return await agent
            .DeserializeSessionAsync(serializedState, jsonSerializerOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        // 🚨 Not drain-gated. The session is saved AFTER the run: a run that was
        // in flight when the process began to drain must still hand its answer
        // over and keep its conversation. Refusing here would throw away a
        // finished turn.
        var agent = await ResolveAsync(cancellationToken, refuseWhileDraining: false).ConfigureAwait(false);

        return await agent
            .SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAsync(cancellationToken).ConfigureAwait(false);

        await AuthorizeRunAsync(session, cancellationToken).ConfigureAwait(false);

        var runOptions = CreateRunOptions();

        var response = await agent.RunAsync(WithoutReservedMarks(messages), session, runOptions, cancellationToken)
            .ConfigureAwait(false);

        await RefuseIfApprovalPendingAsync(ChildRunApproval.Describe(response.Messages), runOptions.RunId!.Value)
            .ConfigureAwait(false);

        await ExternalCallAudit.WriteAsync(_services!, "a2a", _agentName, runOptions.RunId!.Value, cancellationToken)
            .ConfigureAwait(false);

        return response;
    }

    /// <inheritdoc />
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var agent = await ResolveAsync(cancellationToken).ConfigureAwait(false);

        await AuthorizeRunAsync(session, cancellationToken).ConfigureAwait(false);

        var runOptions = CreateRunOptions();
        string? pendingApproval = null;

        // A harness loop hands over its final iteration only: the A2A
        // caller reads this stream as the answer, not as a draft forming.
        await foreach (var update in AgentAnswerStream
            .RunAsync(agent, WithoutReservedMarks(messages), session, runOptions, cancellationToken)
            .ConfigureAwait(false))
        {
            pendingApproval ??= ChildRunApproval.Describe(update.Contents);

            yield return update;
        }

        await RefuseIfApprovalPendingAsync(pendingApproval, runOptions.RunId!.Value).ConfigureAwait(false);

        await ExternalCallAudit.WriteAsync(_services!, "a2a", _agentName, runOptions.RunId!.Value, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the marks only Tracon or the framework may set. A2A carries the caller's metadata onto the message and its
    /// parts, and a mark from outside would change what the content guards think a caller's text is.
    /// </summary>
    private static List<ChatMessage> WithoutReservedMarks(IEnumerable<ChatMessage> messages)
    {
        var cleaned = messages.ToList();

        foreach (var message in cleaned)
        {
            Remove(message.AdditionalProperties);

            foreach (var content in message.Contents)
            {
                Remove(content.AdditionalProperties);
            }
        }

        return cleaned;

        static void Remove(AdditionalPropertiesDictionary? properties)
        {
            if (properties is null)
            {
                return;
            }

            foreach (var key in properties.Keys.Where(GuardInputMarks.IsReservedProperty).ToList())
            {
                properties.Remove(key);
            }
        }
    }

    /// <summary>
    /// Asks the installation's <see cref="IRunAuthorizationHandler"/> whether this caller may start the run, before
    /// anything of the run exists.
    /// </summary>
    /// <param name="session">The conversation the message continues; its identity is what the handler is told.</param>
    /// <param name="cancellationToken">The cancellation token of the call.</param>
    /// <exception cref="TraconExternalCallException">The handler refused, threw, or there is no request to name the caller from.</exception>
    /// <remarks>
    /// <para>
    /// The same question every other run surface asks (<see cref="RunAuthorizationGate"/>): tenant, agent, the
    /// conversation's identity (<c>null</c> for a message that starts none) and the attributed user. It is asked once
    /// per call, after the draining and unknown-agent refusals and before the run is recorded, the model is called
    /// or the history is read, so a refused call opens no run row and costs nothing.
    /// </para>
    /// <para>
    /// A2A carries no HTTP status of its own for a refusal, so it takes the shape every other refusal on this surface
    /// has: a call error, which the A2A library answers as a JSON-RPC error and logs. The caller sees that the call
    /// failed; the operator reads why.
    /// </para>
    /// <para>
    /// A call with no request in scope has no caller to name, and a handler cannot decide about nobody: it is refused
    /// rather than run unasked. The A2A library only calls the proxy from a request.
    /// </para>
    /// </remarks>
    private async ValueTask AuthorizeRunAsync(AgentSession? session, CancellationToken cancellationToken)
    {
        var services = _services!;

        // The attribution limits hold on every surface that starts a run, with or without a handler: an oversized label set
        // is refused here, as the management API refuses it with a 400, instead of being dropped quietly when the run is
        // recorded. The sentence reaches the caller, like the other refusals of this surface that are the caller's to fix.
        if (RunAttributionGate.Validate(services.GetService<IRunAttributionContext>()) is { } invalid)
        {
            throw Refuse(invalid);
        }

        var handler = services.GetService<IRunAuthorizationHandler>();

        if (handler is null)
        {
            return;
        }

        var httpContext = services.GetRequiredService<IHttpContextAccessor>().HttpContext
            ?? throw new TraconExternalCallException(
                $"Agent '{_agentName}' could not be authorized: the call carries no request to name the caller from.")
            {
                AgentName = _agentName,
                Protocol = "a2a",
            };

        var refusal = await RunAuthorizationGate
            .CheckRunAsync(
                handler,
                services.GetRequiredService<ITenantContext>(),
                RunChannel.A2A,
                _agentName,
                session is null ? null : AgentSessionIdentity.GetId(session),
                services.GetService<IRunAttributionContext>(),
                httpContext,
                cancellationToken)
            .ConfigureAwait(false);

        if (refusal is not null)
        {
            throw new TraconExternalCallException(RunAuthorizationGate.RefusalText(refusal))
            {
                AgentName = _agentName,
                Protocol = "a2a",
            };
        }
    }

    private async ValueTask RefuseIfApprovalPendingAsync(string? pending, Guid runId)
    {
        if (pending is null)
        {
            return;
        }

        // Defense layer: the startup check (ExternalSurfaceGuard) already
        // prevents exposing an agent carrying a tool that requires approval,
        // but the definition can be updated AFTERWARD to add an approval-
        // requiring tool. This is the runtime enforcement of the same approval
        // boundary.
        //
        // The run closed AwaitingApproval, and an A2A caller never answers
        // one; it is closed as Failed so it does not wait forever.
        await SessionlessApprovalRun.CloseAsFailedAsync(
            _services!.GetService<RunClosure>(),
            runId,
            _services!.GetRequiredService<ITenantContext>().TenantId,
            _services!.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.a2a.ExternalCall"),
            CancellationToken.None,
            SessionlessApprovalRun.ExternalMessage).ConfigureAwait(false);

        throw Refuse(
            $"Agent '{_agentName}' could not complete: tool '{pending}' requires user approval. " +
            "An externally-invoked agent cannot respond to an approval request.");
    }

    /// <summary>
    /// The refusal of a call, as the protocol's own error.
    /// </summary>
    /// <param name="message">The text for the caller. Tracon wrote it; it carries no configuration.</param>
    /// <returns>The exception to throw.</returns>
    /// <remarks>
    /// The A2A host answers any other exception with a bare "An internal error occurred." and the caller cannot tell a
    /// process that is draining, a name that is not in the catalog, a parameter a message cannot carry and an approval
    /// nobody can answer from a fault. An <see cref="A2AException"/> carries its text to the caller. The code stays the
    /// protocol's internal-error code, as for an agent that cannot be compiled. The <see cref="TraconExternalCallException"/>
    /// stays as the inner exception, so the log keeps the type.
    /// </remarks>
    private A2AException Refuse(string message)
        => new(
            message,
            new TraconExternalCallException(message)
            {
                AgentName = _agentName,
                Protocol = "a2a",
            },
            A2AErrorCode.InternalError);

    private TraconRunOptions CreateRunOptions()
        => new()
        {
            RunId = TraconId.NewId(),

            // A NEW budget with the same template values. Sharing the object
            // itself would let all A2A calls, for the app's lifetime, consume a
            // single budget; each external call must be the root of its own tree.
            Budget = new AgentRunBudget
            {
                MaxDepth = BudgetTemplate.MaxDepth,
                MaxTotalTokens = BudgetTemplate.MaxTotalTokens,
                MaxTotalRuns = BudgetTemplate.MaxTotalRuns,
            },
        };

    private async ValueTask<AIAgent> ResolveAsync(CancellationToken cancellationToken, bool refuseWhileDraining = true)
    {
        var services = _services ?? throw new InvalidOperationException(
            $"The A2A proxy for '{_agentName}' is not attached to a service provider. " +
            "The call to MapTraconA2A() may be missing.");

        // 🚨 Both run paths resolve through here, before a run starts: an A2A
        // message is refused while the process drains, with the same
        // call error an unknown agent gets.
        if (refuseWhileDraining && services.GetRequiredService<ITraconDrainState>().IsDraining)
        {
            throw Refuse(DrainGate.Detail);
        }

        var catalog = services.GetRequiredService<IAgentCatalog>();
        AIAgent? resolved;

        try
        {
            resolved = await catalog.ResolveAsync(_agentName, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TraconException ex) when (UncompilableAgentCall.Matches(ex))
        {
            // The protocol's own error, with a text a caller can act on and no word about the configuration: the
            // exception's message names the key a tenant's operator mis-typed.
            throw new A2AException(
                UncompilableAgentCall.Describe(
                    ex, _agentName, "a2a", services.GetRequiredService<ILoggerFactory>().CreateLogger("Tracon.a2a.ExternalCall")),
                ex,
                A2AErrorCode.InternalError);
        }

        var agent = resolved
            ?? throw Refuse($"There is no agent named '{_agentName}' in the catalog.");

        // An A2A message carries no parameter values; refused as a call
        // error before a run starts, like an unknown agent.
        if (agent.GetService<UnboundParameterGuard>() is { RequiresValues: true } unbound)
        {
            throw Refuse(unbound.Failure().Message);
        }

        return agent;
    }
}
