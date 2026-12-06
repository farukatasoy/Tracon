using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Handles <see cref="JobHandlerKeys.AgentBatch"/> jobs. It runs a registered agent in
/// sequence for each input in the job items.
/// </summary>
/// <remarks>
/// <para>
/// It follows the same HTTP-independent path as the HTTP layer to resolve and run
/// agents. An agent resolved by <see cref="IAgentCatalog.ResolveAsync(string, AgentResolveOptions?, CancellationToken)"/>
/// is already wrapped in the run-recording decorator, so every run writes a normal
/// <c>runs</c> row through <see cref="IRunStore"/>. It processes items <strong>in sequence</strong>
/// because provider rate limits would constrain parallelism. Parallelism between jobs
/// is already provided by <see cref="TraconSchedulingOptions.MaxConcurrentJobs"/>.
/// </para>
/// <para>
/// A structured item (<see cref="BatchItemInput"/>) carries its own parameter
/// values and documents. The values are checked per item against the agent's schema, so
/// one invalid item fails ALONE and the rest of the batch runs. A batch in which no item
/// carries a value keeps the earlier rule: an agent whose required parameter has no
/// default fails the job once, up front, instead of once per item with the same error.
/// An item that names a <c>sessionId</c> fails alone: that member is for a workflow
/// batch item, and an agent batch runs without a session.
/// </para>
/// <para>
/// The job's payload may carry the attribution of whoever queued it, in the
/// envelope <see cref="JobPayload"/> describes. Every item then runs under
/// <see cref="AmbientRunAttributionScope"/> with that user and those labels.
/// </para>
/// </remarks>
internal sealed class AgentBatchJobHandler(
    IAgentCatalog catalog,
    ILogger<AgentBatchJobHandler>? logger = null,
    ParameterizedAgentFactory? parameterFactory = null,
    IRunStore? runStore = null,
    TimeProvider? timeProvider = null,
    RunClosure? closure = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    // The container hands the closer that reaches the sinks; a handler built by hand with only a store gets one that writes
    // the store alone.
    private readonly RunClosure? _closure = closure ?? (runStore is null ? null : RunClosure.For(runStore, timeProvider, logger));

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Opened in THIS method's own body and held across every item
        // run; an AsyncLocal written in a helper would not flow back here.
        // Without it a batch queued under a user ran every item unattributed.
        var queued = QueuedRunAttribution.Read(context.Job, logger);
        // Opened with no user too: a job that names nobody belongs to nobody, and the host's own context (which may answer
        // with a fixed service identity outside a request) is not read in its place.
        using var attribution = AmbientRunAttributionScope.Begin(queued?.UserId, queued?.Labels);

        // Resolved once up front so a job naming no agent fails as a whole, as before.
        var probe = await catalog.ResolveAsync(context.Job.TargetName, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException(
                $"The agent named '{context.Job.TargetName}' was not found. The job will be marked as failed.");

        // Each item is read once: the shape decides whether it carries values,
        // and the loop below runs on the same reading.
        var inputs = new Dictionary<long, BatchItemInput>();
        var anyItemCarriesValues = false;

        foreach (var item in context.Items)
        {
            if (item.Status != JobItemStatus.Pending)
            {
                continue;
            }

            var parsed = BatchItemInput.Parse(item.Input);

            inputs[item.Seq] = parsed;
            anyItemCarriesValues |= parsed.HasParameterValues;
        }

        // A batch whose items carry no parameter values binds every
        // default. An agent whose required parameter has no default fails the
        // job once, here, rather than once per item with the same error. When an
        // item DOES carry values the check moves to the item (below): the batch
        // must not fall because one item forgot a value another supplied.
        if (!anyItemCarriesValues && probe.GetService<UnboundParameterGuard>() is { RequiresValues: true } unbound)
        {
            throw unbound.Failure();
        }

        foreach (var item in context.Items)
        {
            // Retry scenario: when the lease expires and the job is claimed again,
            // items already processed successfully do not run again.
            if (item.Status != JobItemStatus.Pending)
            {
                continue;
            }

            if (await context.IsCancelledAsync(cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            var runId = TraconId.NewId();
            string? error = null;

            try
            {
                var input = inputs[item.Seq];

                if (input.Problem is { } problem)
                {
                    // A malformed structured item fails alone, with its reason;
                    // it is never run as plain text with its JSON as the message.
                    throw new TraconException(problem);
                }

                // 'sessionId' names a workflow run's execution session. An
                // agent batch runs every item without a session, so an item that
                // names one fails rather than running with the id ignored.
                if (input.SessionId is not null)
                {
                    throw new TraconException($"The batch item is malformed: {BatchItemInput.AgentBatchSessionProblem}");
                }

                // Resolved again for every item. A batch can run for hours, and an
                // agent resolved once kept its MCP tools bound to a connection that a
                // server edit or delete had closed - every later item called it. A
                // cache hit while nothing changed. An item whose agent no longer
                // resolves fails on its own, like an item whose run fails.
                var agent = await catalog.ResolveAsync(context.Job.TargetName, cancellationToken: cancellationToken).ConfigureAwait(false)
                    ?? throw new TraconException($"The agent named '{context.Job.TargetName}' no longer exists.");

                IReadOnlyDictionary<string, string>? recordedValues = null;

                // An agent that declares a schema carries the guard the
                // compiler puts on it (no store read to find out); a plain agent
                // and an item without values skip the lookup entirely.
                if (input.HasParameterValues || agent.GetService<UnboundParameterGuard>() is not null)
                {
                    if (parameterFactory is null)
                    {
                        throw new TraconException(
                            "This host cannot bind run parameters: the parameter factory is not registered.");
                    }

                    // Without values the agent the catalog compiled carries its defaults: no second read of the definition.
                    var binding = !input.HasParameterValues && agent.GetService<UnboundParameterGuard>() is { } compiledWithoutValues
                        ? ParameterizedAgentFactory.BindUnbound(context.Job.TargetName, compiledWithoutValues)
                        : await parameterFactory
                            .BindAsync(context.Job.TargetName, version: null, culture: null, input.Parameters, cancellationToken)
                            .ConfigureAwait(false);

                    agent = binding.Agent ?? agent;
                    recordedValues = binding.Values;
                }

                // Documents first, one message each, then the request: the order
                // the synchronous run builds.
                List<ChatMessage> messages =
                [
                    .. input.Documents.Select(DocumentChannelMessageBuilder.Build),
                    new(ChatRole.User, input.Message),
                ];

                var response = await agent
                    .RunAsync(
                        messages,
                        session: null,
                        options: new TraconRunOptions { RunId = runId, ParameterValues = recordedValues },
                        cancellationToken)
                    .ConfigureAwait(false);

                // An item runs without a session, so an approval it stops at
                // can never be answered. The item fails and its run is closed.
                if (SessionlessApprovalRun.StoppedAtApproval(response.Messages))
                {
                    await SessionlessApprovalRun
                        .CloseAsFailedAsync(_closure, runId, context.Job.TenantId, logger, cancellationToken)
                        .ConfigureAwait(false);

                    error = SessionlessApprovalRun.Message;
                }
            }
            catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
            {
                var correlationId = SafeErrorText.NewCorrelationId();

                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        exception,
                        "Batch job item failed: job={JobId} sequence={Seq} agent={AgentName} (ref: {CorrelationId})",
                        context.Job.Id,
                        item.Seq,
                        context.Job.TargetName,
                        correlationId);
                }

                error = SafeErrorText.ForPersistence(exception, correlationId);
            }

            // The report sits OUTSIDE the run's try, as in
            // WorkflowJobHandler. Inside it, a store error while reporting a
            // completed run was caught as the run's failure, and the item was
            // recorded as Failed. A report error now ends the attempt, and
            // the worker decides whether the job is tried again.
            await context.ReportItemAsync(
                new JobItemResult
                {
                    JobId = context.Job.Id,
                    Seq = item.Seq,
                    Status = error is null ? JobItemStatus.Completed : JobItemStatus.Failed,
                    RunId = runId,
                    Error = error,
                },
                cancellationToken).ConfigureAwait(false);
        }
    }
}
