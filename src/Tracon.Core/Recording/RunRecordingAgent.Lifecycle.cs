using System.Diagnostics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Run preparation: identifier and span resolution, run scope construction, and
/// attribution reading — everything that happens before the first store write.
/// </summary>
public sealed partial class RunRecordingAgent
{
    /// <summary>
    /// Returns the options to hand to the inner agent.
    /// </summary>
    /// <param name="options">The options the caller passed to this agent.</param>
    /// <returns>
    /// A plain <see cref="AgentRunOptions"/> with the base properties of
    /// <paramref name="options"/> when it is a <see cref="TraconRunOptions"/>;
    /// otherwise <paramref name="options"/> itself.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Microsoft Agent Framework's function-invocation middleware
    /// (<c>AIAgentBuilder.Use</c> with a <c>FunctionInvocationContext</c>
    /// callback) accepts only <see langword="null"/>, a plain
    /// <see cref="AgentRunOptions"/>, or the sealed <c>ChatClientAgentRunOptions</c>.
    /// It throws <see cref="NotSupportedException"/> for any other type. Every
    /// Tracon endpoint passes <see cref="TraconRunOptions"/>, so a consumer
    /// decorator that added the middleware would fail every run.
    /// </para>
    /// <para>
    /// This agent is the only reader of <see cref="TraconRunOptions"/>: its
    /// fields reach the inner agents through <see cref="TraconRunContext"/>.
    /// A plain type, not <c>ChatClientAgentRunOptions</c>, goes inward because
    /// every <see cref="AIAgent"/> accepts it, and MAF's middleware converts it
    /// itself. A decorator outside this one (<c>Order</c> below 0) still sees
    /// <see cref="TraconRunOptions"/>.
    /// </para>
    /// <para>
    /// The exceptions are a run that a workflow step was given model options for
    /// (a handoff step's tools and instructions) and a run the caller gave
    /// <see cref="TraconRunOptions.AdditionalInstructions"/>: those go inward on
    /// <c>ChatClientAgentRunOptions</c>, the only type the agent reads them from. When both are
    /// present the text of the workflow step comes first and the caller's follows, on a new line,
    /// as Microsoft Agent Framework joins an agent's instructions and a run's.
    /// </para>
    /// </remarks>
    // The copy names each base property by hand. RunOptionsHandoffTests fails
    // when Microsoft Agent Framework adds one, so the copy cannot silently drop
    // it.
    internal static AgentRunOptions? ForInnerAgent(AgentRunOptions? options)
    {
        if (options is not TraconRunOptions traconOptions)
        {
            return options;
        }

        // Cloned first: the caller's own object is never changed.
        var chatOptions = traconOptions.ChatOptions?.Clone();

        if (!string.IsNullOrWhiteSpace(traconOptions.AdditionalInstructions))
        {
            chatOptions ??= new Microsoft.Extensions.AI.ChatOptions();
            chatOptions.Instructions = string.IsNullOrWhiteSpace(chatOptions.Instructions)
                ? traconOptions.AdditionalInstructions
                : $"{chatOptions.Instructions}\n{traconOptions.AdditionalInstructions}";
        }

        AgentRunOptions inner = chatOptions is null
            ? new AgentRunOptions()
            : new ChatClientAgentRunOptions(chatOptions);

        // MEAI001: Microsoft.Extensions.AI marks the continuation token
        // experimental. It is copied, not read: dropping it would silently
        // change what the caller asked for.
#pragma warning disable MEAI001
        inner.ContinuationToken = traconOptions.ContinuationToken;
#pragma warning restore MEAI001
        inner.AllowBackgroundResponses = traconOptions.AllowBackgroundResponses;
        inner.AdditionalProperties = traconOptions.AdditionalProperties?.Clone();
        inner.ResponseFormat = traconOptions.ResponseFormat;

        return inner;
    }

    /// <summary>
    /// Asks the tenant's quota before a run that code starts below a run of the same execution context joins that run's tree.
    /// </summary>
    /// <param name="options">The run's options.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>A task that completes when the run may start.</returns>
    /// <exception cref="TraconTenantQuotaExceededException">The tenant's token or cost quota is spent.</exception>
    /// <remarks>
    /// <para>
    /// An agent step and one agent's call to another ask the tree's quota before they start; a run that a workflow node, a
    /// step run or an agent's tool starts with <see cref="TraconRunOptions.ParentRunId"/> joined the same tree and asked
    /// nothing, so a tenant whose token quota was spent kept calling the model from code. The same question is asked here,
    /// with the same limits: tokens and cost, never runs, because a child adds no run to the counter.
    /// </para>
    /// <para>
    /// The agent call path asks before it reserves the run and marks the options it builds, so that run is not asked twice;
    /// a caller that passes the tree's budget itself (as a loop evaluator does) is still asked. A parent of another tenant
    /// is never joined, so it is never asked either. Only a read: nothing here writes an <c>AsyncLocal</c>.
    /// </para>
    /// </remarks>
    private async ValueTask CheckJoinedTreeQuotaAsync(AgentRunOptions? options, CancellationToken cancellationToken)
    {
        if (options is not TraconRunOptions { ParentRunId: { } parent, TreeStartAdmitted: false } runOptions
            || TraconRunContext.Current is not { } enclosing
            || enclosing.RunId != parent
            || !string.Equals(enclosing.TenantId, _services.TenantContext.TenantId, StringComparison.Ordinal)
            || (runOptions.Budget ?? enclosing.Budget) is not { IsExhausted: false } budget)
        {
            return;
        }

        if (await TreeQuotaGate.RefusalAsync(budget, TreeStartKind.AgentStep, cancellationToken).ConfigureAwait(false) is { } quota)
        {
            // The caller's stop wins over the refusal, as at every other start the quota refuses.
            cancellationToken.ThrowIfCancellationRequested();

            throw TreeQuotaGate.ToException(
                quota,
                $"Could not start agent '{Name ?? InnerAgent.Id}': {quota.Reason} A new child run cannot be started.");
        }
    }

    /// <summary>
    /// Resolves the identifier of the run and opens the root span.
    /// </summary>
    /// <remarks>
    /// <strong>This method is synchronous and must stay synchronous.</strong>
    /// <see cref="Activity.Current"/> is an <c>AsyncLocal</c>: an assignment made inside
    /// an async method does not flow back to the caller when that method returns. If the
    /// span is opened here but is not held in the body of the calling method, the spans of
    /// the inner wrappers and of the model calls become <em>siblings</em> of the root span
    /// instead of <em>children</em>, and the waterfall view draws a wrong hierarchy.
    /// The parent and the root come from <paramref name="lineage"/>, which
    /// <see cref="VerifyNamedLineageAsync"/> checked before: this body reads no store.
    /// </remarks>
    private RunStart PrepareRun(
        AgentSession? session,
        AgentRunOptions? options,
        NamedLineage lineage,
        bool isStreaming,
        TurnDocumentFrame? turnDocuments)
    {
        // When the caller supplies the identifier, that one is used. A streaming endpoint
        // must know the identifier before it writes the first frame; by passing the
        // identifier that it produced itself, it can report the correct identifier to the client.
        var runOptions = options as TraconRunOptions;
        var runId = runOptions?.RunId ?? TraconId.NewId();
        var agentName = Name ?? InnerAgent.Id;
        var tenantId = _services.TenantContext.TenantId;

        // 🚨 Attribution is resolved HERE, in a SYNCHRONOUS body, for the same
        // reason the span and the run scope are: AmbientRunAttributionScope is an
        // AsyncLocal, and resolving it from inside an async continuation would
        // read whatever the caller's execution context happened to restore.
        var attribution = ResolveAttribution(runId);
        var sessionId = session is null ? null : GetSessionId(session);

        // An agent run that names the run it is started in as its parent joins that run's tree, whatever kind the parent is
        // (a workflow, a step, an agent): the root, the depth, the budget, the session and the culture come from the parent's
        // scope when the caller set none. Without them a child opened a second root: it counted a second run on the quota
        // counter, its tokens were missing from the parent's tree totals and cancelling the root did not reach it. A parent
        // of another tenant is never joined: the lineage check dropped it, nothing of its scope is read, and the run starts
        // a tree of its own.
        var enclosing = TraconRunContext.Current;
        var parentScope = lineage.ParentScope;

        // A parent or a root of this tenant named outside the parent's scope (another task, a background job) still places
        // the run below it: when the parent row was read, its real depth and root are used unless the caller overrides depth.
        // With no parent and no root left, the run is a root whatever depth the caller gave: a depth below nothing means nothing.
        var placedOutsideItsParent = parentScope is null && (lineage.ParentRunId is not null || lineage.RootRunId is not null);
        var depth = parentScope is null && !placedOutsideItsParent
            ? 0
            : runOptions?.Depth is > 0
                ? runOptions.Depth
                : parentScope is not null
                    ? parentScope.Depth + 1
                    : lineage.ParentDepth is { } parentDepth
                        ? parentDepth + 1
                        : 1;

        // The run that opened the trace buffer the spans of this run land in closes it. A run below another run in the same
        // execution context must not, or the spans of the whole tree would attach to the child that finishes first.
        var ownsTrace = depth == 0 || enclosing is null;
        var agentVersion = runOptions?.AgentVersion ?? AgentVersion;

        var activity = ActivitySource.StartActivity(TraconDiagnostics.RunActivityName, ActivityKind.Internal);

        if (activity is not null)
        {
            activity.SetTag(TraconDiagnostics.Tags.RunId, runId);
            activity.SetTag(TraconDiagnostics.Tags.AgentName, agentName);
            activity.SetTag(TraconDiagnostics.Tags.TenantId, tenantId);
            activity.SetTag(TraconDiagnostics.Tags.Streaming, isStreaming);

            if (sessionId is not null)
            {
                activity.SetTag(TraconDiagnostics.Tags.SessionId, sessionId);
            }

            if (_identity.ModelId is not null)
            {
                activity.SetTag(TraconDiagnostics.Tags.ModelId, _identity.ModelId);
            }

            if (agentVersion is { } version && _services.IncludeAgentVersionTag)
            {
                activity.SetTag(TraconDiagnostics.Tags.AgentVersion, version);
            }

            if (lineage.ParentRunId is { } parent)
            {
                activity.SetTag(TraconDiagnostics.Tags.ParentRunId, parent);
                activity.SetTag(TraconDiagnostics.Tags.Depth, depth);
            }

            // A root run starts a new trace. A child run continues the same trace: because
            // Activity.Current flows down with the call chain, the span settles under the
            // root span naturally.
            if (ownsTrace)
            {
                _services.TraceCollector?.BeginRun(activity.TraceId.ToString(), activity.SpanId.ToString());
            }
        }

        // 🚨 The writer is created IN THIS METHOD, not inside BeginRunAsync. The scope is
        // written into an AsyncLocal, and an assignment made from inside an async method
        // does not flow back to the caller; if the writer were created there, a child call
        // could not see the writer in the scope and could not write its summary events into
        // the root stream.
        var writer = _services.CreateWriter(runId, _logger, runIdIsNew: runOptions?.RunId is null);

        // Root only: a sub-run's signals stay in its own record, as its loop iterations do.
        writer.LiveSignals = depth == 0 ? runOptions?.AfterLiveSignalRecorded : null;

        // A run below a parent of this execution context shares the parent's budget. A run placed outside its parent's scope
        // cannot reach that budget, so it opens one of its own: its ceiling still holds, and what it spends still reaches the
        // quota counter (as a child: its tokens and cost, never a second run).
        //
        // A budget the caller passes belongs to the tree the caller meant the run to join. When the lineage check dropped
        // a parent or a root the run named, the run is not in that tree, so it does not take that tree's budget: it would
        // spend against the other tree's ceiling and, as a root, rename the other tree's counter after itself. A root never
        // takes a budget whose counter names another tenant either, whatever it named: a root names the counter of the
        // budget it holds, and one tenant's run never re-owns another tenant's counter. Both open a budget of their own
        // below. A child whose parent was kept writes to its root's counter, as every child does, and keeps the budget.
        var givenBudget = runOptions?.Budget is { } given
            && !lineage.Dropped
            && (depth > 0 || given.Account is null || string.Equals(given.Account.TenantId, tenantId, StringComparison.Ordinal))
                ? given
                : null;
        var budget = givenBudget ?? parentScope?.Budget;
        var opensBudget = budget is null && (depth == 0 || parentScope is null);

        if (opensBudget)
        {
            budget = _services.AgentGraph.CreateBudget(_services.TimeProvider);
        }

        // The root names the counter its whole tree adds to, once, on the budget every
        // run in the tree shares. A child that ends after the root, in a task that carries
        // neither the root's tenant nor its user, reads the identity from here when it closes.
        // Assigned afresh by every root, so a reused budget never keeps an earlier root's tenant.
        if ((depth == 0 || opensBudget) && budget is not null)
        {
            budget.Account = new TreeAccount(tenantId, agentName, attribution.UserId, _services.QuotaEnforcer);
        }

        // The session comes from the parent with what the parent knows about it. A run given a session of its own (an
        // AgentSession or an explicit id) keeps that one and takes none of the parent's word about the parent's.
        var explicitSessionId = lineage.SessionIdDropped ? null : runOptions?.SessionId;
        var inheritsSession = sessionId is null && explicitSessionId is null && !lineage.SessionIdDropped;

        // The record of what the caller bound; see TraconRunOptions.ParameterValues. An agent the catalog
        // compiled for resolve-time values carries the same record as a marker (BoundParameterValues);
        // the run option wins when both exist. The run records it and a tool of the root run reads it from the
        // scope: one value, read once, here, in this synchronous body. Where a content guard masked or withheld a
        // value, the record and the tool get what the guard left of it, as the model does.
        var markedValues = InnerAgent.GetService<BoundParameterValues>();
        var suppliedValues = runOptions?.ParameterValues ?? markedValues?.Values;

        if (InnerAgent.GetService<GuardedParameterAgent>() is { } guarded)
        {
            suppliedValues = guarded.Verdict.Recorded(suppliedValues);
        }

        var parameterValues = ParameterValueSet.AsReadOnly(suppliedValues);

        var scope = new AgentRunScope
        {
            RunId = runId,
            RootRunId = lineage.RootRunId
                ?? parentScope?.RootRunId
                ?? lineage.ParentRootRunId
                ?? (depth > 0 ? lineage.ParentRunId : null)
                ?? runId,

            // A sub-agent receives no values (the same rule as a call from a direct run), so only a root has them. Who
            // supplied them is the surface's to say; a marker without a surface's word is the embedding code's own call,
            // and anything else is read as the client's.
            Parameters = depth == 0 ? parameterValues : null,
            ParameterSource = runOptions?.ParameterSource
                ?? (runOptions?.ParameterValues is null && markedValues is not null
                    ? ParameterValueSource.Caller
                    : ParameterValueSource.Client),
            Depth = depth,
            AgentName = agentName,
            TenantId = tenantId,

            // The session identifier in the scope is defined more BROADLY than the one in
            // the run record: MAF does not pass a session to a child run, but the content
            // that is produced there still belongs to the root session.
            // `RunStartInfo.SessionId` (that is, runs.session_id) DOES NOT USE this fallback
            // and keeps its meaning.
            SessionId = sessionId ?? explicitSessionId ?? (inheritsSession ? parentScope?.SessionId : null),

            // Same attribution the run record gets - see the remark below on
            // 'attribution'. Read here, in the SAME synchronous body, so it is
            // visible in the scope from the moment TraconRunContext.SetCurrent
            // runs.
            UserId = attribution.UserId,
            Labels = attribution.Labels,
            Budget = budget,

            // The culture the root was requested with, and the same value in every sub-run below it: the sub-run's
            // options carry the parent scope's value. Read from the options here, in this synchronous body, like the
            // rest of the scope.
            Culture = runOptions?.Culture ?? parentScope?.Culture,
            Writer = writer,
            ExtraUsage = new SideChannelUsageAccumulator(),

            // A fresh one for every run, a sub-run included: the model pipeline adds to the accumulator of the scope the
            // call runs in, and a sub-run's own scope keeps its calls off the run that called it.
            ObservedUsage = new ObservedUsageAccumulator(),
            ToolUsage = new ToolUsageAccumulator(),
            HostedCalls = new HostedCallLedger(),
            ContextRecord = new ContextRecordClaim(),

            // The model pipeline puts them into each call of this run; a sub-run has a scope of its own and none.
            TurnDocuments = turnDocuments,
            TurnFiles = new TurnFileLedger(),

            // What the tools of this run measure beyond tokens adds up here and
            // reaches the tree's budget the moment it does.
            NonTokenCost = new NonTokenCostAccumulator(_services.PricingCurrency, budget),
            ToolAuthorization = new ToolAuthorizationAccumulator(),
            ToolCallGates = new ToolCallGateLedger(),
            ToolExplainedFailures = new ToolExplainedFailureAccumulator(),

            // Made here with the rest of the scope, never by the tool chain: a layer that opened a scope in an
            // async helper would leave this ledger empty for the recorder that reads it.
            ToolCalls = new ToolCallLedger(_services.TimeProvider),
            FallbackAttribution = new FallbackModelAttribution(),
            AgentVersion = agentVersion,
            ExperimentId = runOptions?.ExperimentId,
            Variant = runOptions?.Variant,
            SuspendsWorkflowOnApproval = runOptions?.SuspendsWorkflowOnApproval ?? false,
            WorkflowSession = runOptions?.WorkflowSession ?? (inheritsSession ? parentScope?.WorkflowSession : null),

            // Paired with SessionId above: the session that carries an identity, or the root's for a run below it.
            RecordSession = sessionId is not null
                ? session
                : runOptions?.RecordSession ?? (inheritsSession ? parentScope?.RecordSession : null),
            AcceptsToolInput = depth == 0 && (runOptions?.AcceptsToolInput ?? false),
            ToolInputAnswers = runOptions?.ToolInputAnswers,
            ToolInputs = new ToolInputLedger(),
            AfterLoopIterationRecorded = depth == 0 ? runOptions?.AfterLoopIterationRecorded : null,
            AfterClientCallWithheldRecorded = depth == 0 ? runOptions?.AfterClientCallWithheldRecorded : null,
            Injection = InnerAgent.GetService<MessageInjectionMarker>() is not null
                ? new RunInjectionTracker(runId, depth == 0 ? runOptions?.ContinuedFromRunId : null)
                : null,
        };

        return new RunStart(
            scope,
            writer,
            sessionId,
            isStreaming,
            activity,
            lineage.ParentRunId,
            runOptions?.Kind ?? RunKind.Agent,
            agentVersion,
            runOptions?.ExperimentId,
            runOptions?.Variant,

            // The lineage link is meaningful only on a ROOT run: the child calls of a replay
            // do not correspond to the child calls of the source tree.
            depth == 0 ? runOptions?.ReplayOfRunId : null,

            // Same rationale as ReplayOfRunId immediately above.
            depth == 0 ? runOptions?.ContinuedFromRunId : null,

            // Attribution IS written on child runs too, unlike the lineage link: a
            // per-user cost report that stopped at the root would under-report every
            // agent that calls other agents.
            attribution.UserId,
            attribution.Labels,

            // The same record the scope holds; see above.
            parameterValues,
            ownsTrace);
    }

    /// <summary>
    /// Creates the run scope. It only builds objects in memory and performs no I/O —
    /// therefore it neither throws an exception nor gets canceled.
    /// </summary>
    /// <remarks>
    /// creating the scope was DELIBERATELY separated from
    /// <see cref="WriteRunStartAsync"/> (the step that performs I/O and can be canceled).
    /// In the old single-piece <c>BeginRunAsync</c>, the scope was created only after
    /// <see cref="SaveInputAsync"/> returned SUCCESSFULLY; and <c>SaveInputAsync</c>
    /// DELIBERATELY does not swallow <see cref="OperationCanceledException"/> (so
    /// that a real cancellation is not silenced). The result: while the RunStarted event
    /// was ALREADY written to the store (a separate, EARLIER write), if the client dropped
    /// the connection in this narrow window, the exception escaped the method WITHOUT ever
    /// ENTERING the try/finally safety net of the caller — the run stayed hanging in
    /// Running forever (note that the RunReconciliationOptions default is off as well, so
    /// there is no self-healing). The scope is now created BEFORE the I/O, INSIDE the
    /// try/finally of the caller; this way the safety net can call
    /// <see cref="CompleteAsync"/> with a complete <see cref="RunRecordingScope"/> even when
    /// <see cref="WriteRunStartAsync"/> is canceled.
    /// </remarks>
    private RunRecordingScope CreateScope(RunStart start)
        => new(
            start.Writer,
            start.Activity,
            new ToolInvocationTracker(
                start.Scope.RunId,
                start.IsStreaming,
                _services.TimeProvider,
                start.Scope.ToolUsage,
                start.Scope.TenantId,
                start.Scope.ToolAuthorization,
                start.Scope.ToolExplainedFailures,
                start.Scope.ToolCalls),
            start.Scope.AgentName!,
            start.Scope.TenantId!,
            _services.TimeProvider.GetTimestamp(),
            start.Scope.Budget,
            start.Scope.ExtraUsage,
            OwnsTrace: start.OwnsTrace,
            AgentVersion: start.AgentVersion,
            RunId: start.Scope.RunId,
            RootRunId: start.Scope.RootRunId,
            Depth: start.Scope.Depth,
            SessionId: start.SessionId,
            Kind: start.Kind,
            FallbackAttribution: start.Scope.FallbackAttribution,
            UserId: start.UserId,
            NonTokenCost: start.Scope.NonTokenCost,
            HostedCalls: start.Scope.HostedCalls,
            ToolCalls: start.Scope.ToolCalls,
            ObservedUsage: start.Scope.ObservedUsage);

    /// <summary>
    /// Reads the run's attribution.
    /// </summary>
    /// <remarks>
    /// Must be called from a SYNCHRONOUS body. See the note at the call site.
    /// The guarantees (a faulty implementation cannot kill the run, an oversized
    /// attribution is dropped whole rather than trimmed, the label map is frozen)
    /// live in <see cref="RunAttributionReader"/> so that every recording path —
    /// agent and workflow alike — shares ONE implementation of them.
    /// </remarks>
    private (string? UserId, IReadOnlyDictionary<string, string>? Labels) ResolveAttribution(Guid runId)
        => RunAttributionReader.Read(
            _services.AttributionContext,
            (message, exception) => _logger.LogWarning(
                exception,
                "{Message} Run {RunId} continues and is recorded with no user and no labels.",
                message,
                runId));

    /// <summary>What is known after the root span opens and before the store is written.</summary>
    private sealed record RunStart(
        AgentRunScope Scope,
        RunEventWriter Writer,
        string? SessionId,
        bool IsStreaming,
        Activity? Activity,
        Guid? ParentRunId,
        RunKind Kind,
        int? AgentVersion,
        Guid? ExperimentId,
        string? Variant,
        Guid? ReplayOfRunId,
        Guid? ContinuedFromRunId,
        string? UserId,
        IReadOnlyDictionary<string, string>? Labels,
        IReadOnlyDictionary<string, string>? ParameterValues,
        bool OwnsTrace);
}
