using System.Globalization;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Executes <see cref="JobHandlerKeys.Eval"/> jobs: runs every case in an eval suite
/// against the agent being measured and writes the results to <see cref="IEvalStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// The same HTTP-independent path used by the HTTP layer and
/// <see cref="AgentBatchJobHandler"/> to resolve and run an agent is followed
/// here: each case is run in a <strong>new session</strong> (session: null) on
/// the agent resolved via <see cref="IAgentCatalog.ResolveAsync(string, AgentResolveOptions?, CancellationToken)"/>.
/// Since the agent is already wrapped by the run-recording decorator, each
/// call naturally produces its own <c>runs</c> row.
/// </para>
/// <para>
/// A multi-turn case calls the agent once per turn, without a session: the
/// messages of each call are the case's opening messages followed by every
/// earlier turn's query and real response, so a turn's recorded input is the
/// conversation it saw. Each turn is judged on its own.
/// </para>
/// <para>
/// The general job queue (<see cref="IJobStore"/>) carries only progress
/// (how many cases done/failed) and the lease/retry state machine; the rich
/// result (query, output, scores) is stored in <see cref="IEvalStore"/>,
/// independent of the job item. The job item's <see cref="JobItemRecord.Input"/>
/// field carries an <see cref="EvalCase.Id"/>.
/// </para>
/// </remarks>
internal sealed class EvalJobHandler(
    IEvalStore evalStore,
    IAgentCatalog catalog,
    ParameterizedAgentFactory parameterized,
    EvalCheckRegistry checkRegistry,
    IEvalEvaluatorFactory evaluatorFactory,
    ILogger<EvalJobHandler>? logger = null,
    IWebhookPublisher? webhookPublisher = null,
    IOptionsMonitor<TraconSchedulingOptions>? schedulingOptions = null,
    TimeProvider? timeProvider = null,
    RunClosure? closure = null) : IJobHandler
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    // The closer is the one the container registers: it reaches the run event sinks, and its store is the run store the usage
    // is read from. A handler built without one reads no usage and closes no run.
    private readonly IRunStore? _runStore = closure?.Store;
    private readonly RunClosure? _closure = closure;

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var payload = EvalJobPayload.TryRead(context.Job.Payload) ?? throw new TraconException(EvalJobPayload.MissingSuiteName);
        var (suiteName, measuredModel, numRepetitions, agentVersion) = (payload.SuiteName, payload.MeasuredModel, payload.Repetitions, payload.AgentVersion);

        // 🚨 Opened in THIS method's own body and held across every case run: an AsyncLocal written in a helper would not
        // flow back here. The case runs spend real model tokens, so they are recorded, charged and authorized as whoever
        // queued the eval. Opened even with no user: a job that names nobody belongs to nobody, and the host's own context
        // is not read in its place. The payload reader already dropped a value that breaks a limit, so this cannot throw.
        using var attribution = AmbientRunAttributionScope.Begin(payload.UserId, payload.Labels);

        var suite = await evalStore.GetSuiteAsync(context.Job.TenantId, suiteName, cancellationToken).ConfigureAwait(false)
            ?? throw new TraconException($"No eval suite named '{suiteName}' was found.");

        var evalRun = await evalStore
            .GetRunByJobIdAsync(context.Job.TenantId, context.Job.Id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new TraconException($"No eval run record was found for job id '{context.Job.Id}'.");

        // A closed run is final (IEvalStore): its outcome is already written, and the store refuses every write this attempt
        // would make. The cases are not run, so the model is not paid for an outcome nobody records, and the job ends with
        // the run's own outcome. A Completed run was closed by an earlier attempt whose write landed although the attempt
        // saw it fail: every case already ran, so the job completes. A Failed or Cancelled run fails the job for good: the
        // row was closed Failed while the job was written after all (the enqueue and its read back both failed), or the run
        // was cancelled before this attempt.
        if (evalRun.Status == EvalRunStatus.Completed)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Eval run {EvalRunId} is already Completed; job {JobId} runs no case again.", evalRun.Id, context.Job.Id);
            }

            return;
        }

        if (evalRun.Status is not (EvalRunStatus.Pending or EvalRunStatus.Running))
        {
            throw new JobPermanentFailureException(
                ClosedRunCode(evalRun.Status),
                $"Eval run {evalRun.Id} is already {evalRun.Status}; its cases are not run.");
        }

        SuiteOutcome outcome;

        // ONLY the cases sit in this try. The write that closes the
        // run sat in it too, so a store error while recording a finished eval
        // was caught here as the eval's own failure: the run was written Failed
        // and the error thrown on, and the worker ran the job again or dropped it.
        try
        {
            outcome = await RunSuiteAsync(context, suite, evalRun, measuredModel, numRepetitions, agentVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    exception,
                    "Eval run attempt failed: run={EvalRunId} suite={SuiteName}",
                    evalRun.Id,
                    suiteName);
            }

            // The job is retried after this throw while attempts remain, so only the last attempt's failure is the eval's
            // outcome. A final failure is the last attempt whatever attempts are left: the worker does not run it again.
            // The limit is the one the worker applies to this job (the context carries it): a setting read here could
            // differ from it after a reload.
            //
            // 🚨 An attempt that will be retried writes nothing. It used to write Failed, and a client that read Failed as
            // the end (the console, a script that polls) stopped while the retry went on to complete the same eval run.
            // The run stays Running, with the counts of the cases already reported, until an attempt closes it.
            if (FinalFailure.IsFinal(exception) || context.Job.Attempt >= context.MaxAttempts)
            {
                // The write that records the failure is tried again, and a store error it still meets is logged, never
                // thrown: thrown, it replaced the attempt's own failure, and the worker judged the store error instead
                // (a final failure was run again).
                var closed = false;

                try
                {
                    var failed = new EvalRunCompletion
                    {
                        EvalRunId = evalRun.Id,
                        Status = EvalRunStatus.Failed,
                        CompletedAt = _clock.GetUtcNow(),
                        Total = evalRun.Total,
                        Passed = 0,
                        Failed = evalRun.Total,
                    };

                    closed = await new JobOutcomeWriteRetry(context.Job.Id, schedulingOptions?.CurrentValue, _clock, logger)
                        .RunAsync(
                            () => evalStore.CompleteRunAsync(failed, CancellationToken.None),
                            $"record eval run {evalRun.Id} as failed",
                            cancellationToken)
                        .ConfigureAwait(false)
                        || await HoldsAsync(context.Job.TenantId, failed).ConfigureAwait(false);
                }
                catch (Exception storeException) when (OperationCancellation.IsFailure(storeException, cancellationToken))
                {
                    if (logger is not null && logger.IsEnabled(LogLevel.Error))
                    {
                        logger.LogError(storeException, "Eval run {EvalRunId} could not be recorded as failed.", evalRun.Id);
                    }
                }

                // Only the write that closed the run tells subscribers how it ended. A run another writer closed first (the
                // job was cancelled) ended otherwise, and a failed write leaves the worker to close it.
                if (closed)
                {
                    await PublishCompletedAsync(
                        context.Job.TenantId,
                        evalRun with { Status = EvalRunStatus.Failed, Passed = 0, Failed = evalRun.Total },
                        suiteName,
                        suite.AgentName).ConfigureAwait(false);
                }
                else if (logger is not null && logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Eval run {EvalRunId} was not recorded as failed: it was closed already, or the write failed.", evalRun.Id);
                }
            }

            throw;
        }

        // If the job was cancelled while the cases were running, close the eval run as Cancelled rather than
        // Completed so the eval run status does not contradict the cancelled job.
        var completion = outcome.Completion;
        var cancelledWhileRunning = cancellationToken.IsCancellationRequested;
        if (cancelledWhileRunning)
        {
            completion = completion with { Status = EvalRunStatus.Cancelled };
        }

        // The cases are done; a store error from here on is the store's. The
        // write is tried again, and the completion is the same on every try. If
        // the store keeps refusing it, the error goes to the worker, and the
        // next attempt runs no case again: every case's item is already
        // reported, so it only repeats this write.
        var recorded = await new JobOutcomeWriteRetry(context.Job.Id, schedulingOptions?.CurrentValue, _clock, logger)
            .RunAsync(
                () => evalStore.CompleteRunAsync(completion, CancellationToken.None),
                $"record eval run {evalRun.Id}'s outcome",
                cancellationToken)
            .ConfigureAwait(false)
            || await HoldsAsync(context.Job.TenantId, completion).ConfigureAwait(false);

        // A run another writer closed while the cases ran (the job was cancelled, the endpoint closed the run) keeps that
        // outcome: the store refused this one, so subscribers are not told an outcome the run does not have. The job still
        // ends as its handler returned: its cases ran and their items are reported.
        if (!recorded)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Eval run {EvalRunId} was closed with another outcome while its cases ran; the outcome {Status} was not written.",
                    evalRun.Id,
                    completion.Status);
            }

            return;
        }

        if (!cancelledWhileRunning)
        {
            await PublishCompletedAsync(context.Job.TenantId, outcome.Summary, suite.Name, suite.AgentName).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells whether a run the store refused to close already holds the outcome a close wrote: a try whose write landed
    /// but whose answer was lost on the wire is tried again, and the try that answers finds the run closed.
    /// </summary>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="completion">The close that was refused.</param>
    /// <returns>
    /// <see langword="true"/> when the run is closed with this close's status and counts; <see langword="false"/> when it
    /// holds another outcome, or when it cannot be read.
    /// </returns>
    /// <remarks>
    /// The status and the counts are compared, not the close time: a store may keep the time at a coarser precision than
    /// the clock gave. A run another writer closed with the same status and counts holds the very outcome this close
    /// would have written, so telling subscribers about it tells them what the run holds.
    /// </remarks>
    private async ValueTask<bool> HoldsAsync(string tenantId, EvalRunCompletion completion)
    {
        try
        {
            var stored = await evalStore.GetRunAsync(tenantId, completion.EvalRunId, CancellationToken.None).ConfigureAwait(false);

            return stored is not null &&
                stored.Status == completion.Status &&
                stored.Total == completion.Total &&
                stored.Passed == completion.Passed &&
                stored.Failed == completion.Failed;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Eval run {EvalRunId} could not be read back after the store refused its close.", completion.EvalRunId);
            }

            return false;
        }
    }

    /// <summary>The stable code a job fails with when its eval run was already closed: <c>eval-run.already-failed</c>.</summary>
    /// <param name="status">The run's status.</param>
    /// <returns>The code, which names the status.</returns>
    internal static string ClosedRunCode(EvalRunStatus status) => status switch
    {
        EvalRunStatus.Failed => "eval-run.already-failed",
        EvalRunStatus.Cancelled => "eval-run.already-cancelled",
        _ => "eval-run.already-closed",
    };

    /// <summary>Runs the suite's cases and returns what the eval run is closed with.</summary>
    /// <remarks>
    /// Writes nothing that closes the run: the caller writes the returned
    /// completion outside the try that guards the cases, so a store error on
    /// that write is never taken for a failed case.
    /// </remarks>
    private async ValueTask<SuiteOutcome> RunSuiteAsync(
        JobContext context,
        EvalSuite suite,
        EvalRun evalRun,
        string? measuredModel,
        int numRepetitions,
        int? agentVersion,
        CancellationToken cancellationToken)
    {
        var descriptors = await catalog.ListAsync(cancellationToken).ConfigureAwait(false);
        var descriptor = descriptors.FirstOrDefault(
            candidate => string.Equals(candidate.Name, suite.AgentName, StringComparison.Ordinal));

        // 🚨 Read separately from the resolved AIAgent below: a parameterized
        // agent cannot be evaluated with ONE shared compiled instance - each
        // case can carry different AgentParameter values, so each case's
        // instructions text (after binding) can differ. Null for an agent with
        // no definition (a factory agent, an agent source's), exactly like
        // AgentParameterGate on the HTTP side; such an agent has no schema and
        // every case below runs against the shared `agent`.
        //
        // Read BEFORE the row is marked running: a pinned version's
        // model is that version's, not the current definition's the catalog
        // lists.
        //
        // The same lookup as the /run gate: a definition registered in code
        // wins over a stored one, as it does in the catalog.
        FoundDefinition sourceFound;

        if (agentVersion is { } pinnedVersion)
        {
            // The rule the starter applied. It said yes when the job was queued, so the version went away since then, and
            // another attempt would not find it either.
            (sourceFound, var answer) = await parameterized
                .FindVersionAsync(suite.AgentName, pinnedVersion, cancellationToken)
                .ConfigureAwait(false);

            if (answer != PinnedVersionAnswer.Exists)
            {
                throw new JobPermanentFailureException(
                    "eval-run.version-not-found",
                    $"Agent '{suite.AgentName}' has no version {pinnedVersion}.");
            }
        }
        else
        {
            sourceFound = await parameterized
                .FindAsync(suite.AgentName, version: null, cancellationToken)
                .ConfigureAwait(false);
        }

        // The measured model goes into the definition before anything reads it, so both compile paths below run it and
        // the case runs record it. The starter refused an agent with no definition; this one changed after the job was
        // queued.
        if (measuredModel is not null)
        {
            // A source that could not be read is not an agent without a definition: this attempt fails and the job is
            // tried again.
            sourceFound.ThrowIfSourceFailed();

            sourceFound = sourceFound.Definition is { } own
                ? sourceFound with { Definition = AgentModelOverride.ForMeasurement(own, measuredModel) }
                : throw new JobPermanentFailureException(
                    "eval-run.model-not-selectable",
                    $"Agent '{suite.AgentName}' has no definition to run with model '{measuredModel}'.");
        }

        var sourceDefinition = sourceFound.Definition;

        // The version is pinned: an eval run must answer "how good is this
        // version", even if the definition is updated while the run is in
        // progress.
        await evalStore
            .MarkRunRunningAsync(
                evalRun.Id,
                agentVersion ?? descriptor?.Version,
                sourceDefinition?.Model.Model ?? descriptor?.Model?.Model,
                cancellationToken)
            .ConfigureAwait(false);

        // Eval is independent of the concept of an experiment: it runs against
        // a fixed version, not a variant.
        //
        // A measured model is compiled outside the catalog: the catalog's compiled agent, and its cache, run the
        // definition's own model.
        var agent = measuredModel is not null
            ? await parameterized.CompileAsync(sourceFound, culture: null, values: null, cancellationToken).ConfigureAwait(false)
            : agentVersion is { } version
                ? await catalog.ResolveAsync(suite.AgentName, new AgentResolveOptions { Version = version }, cancellationToken).ConfigureAwait(false)
                    ?? throw new TraconException($"Version {version} of agent '{suite.AgentName}' was not found.")
                : await catalog.ResolveAsync(suite.AgentName, cancellationToken: cancellationToken).ConfigureAwait(false)
                    ?? throw new TraconException(
                        $"No agent named '{suite.AgentName}' exists in the catalog. The eval suite's agent may have been deleted.");

        // The catalog serves an agent that declares parameters, and the lookup above could not read them: the cases' own
        // values would be dropped, and every case would fail for good over a source that may answer the next attempt.
        if (agent.GetService<UnboundParameterGuard>() is not null)
        {
            sourceFound.ThrowIfSourceFailed();
        }

        var cases = await evalStore.ListCasesAsync(suite.Id, cancellationToken).ConfigureAwait(false);
        var casesById = cases.ToDictionary(static evalCase => evalCase.Id);

        var checks = checkRegistry.BuildChecks(suite.Checks);

        if (checks.Count == 0)
        {
            throw new TraconException(
                $"Suite '{suite.Name}' has no checks; at least one check is required.");
        }

        // The seam, not a hard-coded LocalEvaluator: the default factory still
        // builds one from these very checks, so registering nothing keeps the
        // previous behaviour exactly (IEvalEvaluatorFactory).
        var evaluator = evaluatorFactory.Create(checks)
            ?? throw new TraconException(
                $"{evaluatorFactory.GetType().Name} returned no evaluator for suite '{suite.Name}'.");

        var passedCases = 0;
        var failedCases = 0;
        long inputTokens = 0;
        long outputTokens = 0;
        var cancelled = false;
        IReadOnlyList<EvalCaseResult>? earlierResults = null;

        foreach (var item in context.Items)
        {
            if (item.Status != JobItemStatus.Pending)
            {
                // Retry scenario: previously processed items are not re-run
                // when the lease expires and the job is picked up again.
                if (item.Status == JobItemStatus.Completed)
                {
                    passedCases++;
                }
                else if (item.Status == JobItemStatus.Failed)
                {
                    failedCases++;
                }

                // The tokens that case spent are not in this attempt's own sums, which died with the attempt that ran it. The
                // run of each repetition kept them on its record.
                if (Guid.TryParse(item.Input, out var earlierCaseId))
                {
                    earlierResults ??= await evalStore.ListCaseResultsAsync(evalRun.TenantId, evalRun.Id, cancellationToken).ConfigureAwait(false);

                    var (earlierInput, earlierOutput) = await TokensOfEarlierCaseAsync(earlierResults, earlierCaseId, cancellationToken).ConfigureAwait(false);

                    inputTokens += earlierInput;
                    outputTokens += earlierOutput;
                }

                continue;
            }

            if (await context.IsCancelledAsync(cancellationToken).ConfigureAwait(false))
            {
                cancelled = true;
                break;
            }

            if (!Guid.TryParse(item.Input, out var caseId) || !casesById.TryGetValue(caseId, out var evalCase))
            {
                failedCases++;
                await context.ReportItemAsync(
                    new JobItemResult
                    {
                        JobId = context.Job.Id,
                        Seq = item.Seq,
                        Status = JobItemStatus.Failed,
                        Error = "The case no longer exists; it may have been deleted from the suite.",
                    },
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            var (casePassed, caseInputTokens, caseOutputTokens, caseCancelled) = await RunCaseAsync(
                context,
                evalRun,
                evalCase,
                agent,
                sourceFound,
                agentVersion,
                evaluator,
                suite.Name,
                numRepetitions,
                cancellationToken).ConfigureAwait(false);

            inputTokens += caseInputTokens;
            outputTokens += caseOutputTokens;

            // A job cancelled between the turns of a case: the case is not
            // reported, but the tokens its turns spent are counted.
            if (caseCancelled)
            {
                cancelled = true;
                break;
            }

            if (casePassed)
            {
                passedCases++;
            }
            else
            {
                failedCases++;
            }

            await context.ReportItemAsync(
                new JobItemResult
                {
                    JobId = context.Job.Id,
                    Seq = item.Seq,
                    Status = casePassed ? JobItemStatus.Completed : JobItemStatus.Failed,
                    Error = casePassed ? null : "One or more checks failed.",
                },
                cancellationToken).ConfigureAwait(false);
        }

        var status = cancelled ? EvalRunStatus.Cancelled : EvalRunStatus.Completed;

        return new SuiteOutcome(
            new EvalRunCompletion
            {
                EvalRunId = evalRun.Id,
                Status = status,
                CompletedAt = _clock.GetUtcNow(),
                Total = cases.Count,
                Passed = passedCases,
                Failed = failedCases,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
            },
            evalRun with
            {
                Status = status,
                AgentVersion = agentVersion ?? evalRun.AgentVersion,
                Total = cases.Count,
                Passed = passedCases,
                Failed = failedCases,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
            });
    }

    /// <summary>The tokens the runs of one case spent in an earlier attempt of the job, read from their run records.</summary>
    /// <param name="results">The case results the eval run holds.</param>
    /// <param name="caseId">The case.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The input and output tokens of the case's runs - every turn's run for a multi-turn case. A run with no record (a store that
    /// does not keep runs, or a run its retention removed) and a result with no run (a case refused before it ran) add nothing, as
    /// they did when the attempt was the first.
    /// </returns>
    private async ValueTask<(long Input, long Output)> TokensOfEarlierCaseAsync(
        IReadOnlyList<EvalCaseResult> results,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        long input = 0;
        long output = 0;

        if (_runStore is null)
        {
            return (input, output);
        }

        // A multi-turn result's own RunId is its last turn's: the turns name every run.
        var runIds = results
            .Where(result => result.CaseId == caseId)
            .SelectMany(static result => result.TurnResults.Count > 0
                ? result.TurnResults.Select(static turn => turn.RunId)
                : [result.RunId]);

        foreach (var runId in runIds)
        {
            if (runId is not { } recorded)
            {
                continue;
            }

            var usage = (await _runStore.GetRunAsync(recorded, cancellationToken).ConfigureAwait(false))?.Usage;

            input += usage?.InputTokens ?? 0;
            output += usage?.OutputTokens ?? 0;
        }

        return (input, output);
    }

    /// <summary>What a finished suite closes its eval run with.</summary>
    /// <param name="Completion">The write that closes the run.</param>
    /// <param name="Summary">The run as <c>eval.completed</c> reports it.</param>
    private readonly record struct SuiteOutcome(EvalRunCompletion Completion, EvalRun Summary);

    /// <summary>Publishes <c>eval.completed</c> for an evaluation run that reached its final status.</summary>
    /// <remarks>
    /// The payload is a summary (counts and tokens), never a case's input or
    /// output. A failure here is logged and changes nothing about the run.
    /// <para>
    /// The run is read back after it was closed: <paramref name="evalRun"/> was read before the run was marked running, so on
    /// the first attempt it names neither the agent version nor the model. If the store cannot be read, the event goes out
    /// with what this attempt knows.
    /// </para>
    /// </remarks>
    // eval.completed was documented and accepted on subscribe, but no code
    // published it.
    private async ValueTask PublishCompletedAsync(string tenantId, EvalRun evalRun, string suiteName, string? agentName)
    {
        if (webhookPublisher is null)
        {
            return;
        }

        try
        {
            evalRun = await evalStore.GetRunAsync(tenantId, evalRun.Id, CancellationToken.None).ConfigureAwait(false) ?? evalRun;
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Eval run {EvalRunId} could not be read back for its eval.completed webhook.", evalRun.Id);
            }
        }

        try
        {
            await webhookPublisher.PublishAsync(
                tenantId,
                WebhookEvents.EvalCompleted,
                new WebhookEventPayload
                {
                    OccurredAt = _clock.GetUtcNow(),
                    Eval = new WebhookEvalSummary
                    {
                        EvalRunId = evalRun.Id.ToString(),
                        SuiteName = suiteName,
                        AgentName = agentName,
                        AgentVersion = evalRun.AgentVersion,
                        ModelId = evalRun.ModelId,
                        Status = evalRun.Status.ToString(),
                        Total = evalRun.Total,
                        Passed = evalRun.Passed,
                        Failed = evalRun.Failed,
                        InputTokens = evalRun.InputTokens,
                        OutputTokens = evalRun.OutputTokens,
                    },
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, CancellationToken.None))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "The eval.completed webhook of eval run {EvalRunId} could not be published.", evalRun.Id);
            }
        }
    }

    private async ValueTask<(bool Passed, long InputTokens, long OutputTokens, bool Cancelled)> RunCaseAsync(
        JobContext context,
        EvalRun evalRun,
        EvalCase evalCase,
        AIAgent agent,
        FoundDefinition sourceFound,
        int? agentVersion,
        IAgentEvaluator evaluator,
        string evalName,
        int numRepetitions,
        CancellationToken cancellationToken)
    {
        var turns = evalCase.GetTurns();

        // Checked before any model call: a case a store handed back with more
        // turns than a case may have, or with a turn that asks nothing, would
        // otherwise spend tokens on a conversation nobody wrote.
        if (TurnRuleError(turns) is { } turnError)
        {
            await RecordRefusedCaseAsync(evalRun, evalCase, turnError, cancellationToken).ConfigureAwait(false);

            return (false, 0, 0, false);
        }

        // The values the case run is bound with, defaults included - what every
        // other run path records (ParameterizedAgentFactory.BindAsync), so a
        // replay of this run, or a promotion of it, repeats them. Null for an
        // agent that declares no parameters.
        IReadOnlyDictionary<string, string>? boundValues = null;

        // 🚨 Checked BEFORE any call reaches the provider - the same
        // "missing/unknown parameter never runs" rule
        // POST /api/agents/{name}/run applies (AgentParameterGate). A
        // parameterless case run against a parameterless agent (the
        // overwhelming majority) never reaches AgentParameterValidator at
        // all: schema.Count == 0 short-circuits inside ValidateValues.
        if (sourceFound.Definition is { Parameters.Count: > 0 } schemaDefinition)
        {
            var validation = parameterized.Validate(schemaDefinition.Parameters, evalCase.Parameters);

            if (!validation.IsValid)
            {
                var reason = string.Join(
                    " ",
                    validation.Errors.Select(static error =>
                    {
                        var kind = error.Code switch
                        {
                            AgentParameterValidator.MissingParameterCode => "Missing",
                            AgentParameterValidator.ValueTooLongCode => "Too long",
                            _ => "Unknown",
                        };

                        return $"{kind} parameter '{error.ParameterName}'.";
                    }));

                await RecordRefusedCaseAsync(evalRun, evalCase, reason, cancellationToken).ConfigureAwait(false);

                return (false, 0, 0, false);
            }

            // 🚨 Never CompiledAgentCache - see CompileParameterizedAsync's
            // remarks. Each case in the suite can carry different values, so
            // this compiles fresh once per case, not once per suite the way
            // the shared `agent` above does. This bypasses IAgentCatalog
            // entirely (not just the cache); the factory applies the decorator
            // chain itself - otherwise this case's run would go out
            // undecorated: no run recording, no telemetry.
            agent = await parameterized
                .CompileAsync(sourceFound, culture: null, evalCase.Parameters, cancellationToken)
                .ConfigureAwait(false);

            boundValues = ParameterValueSet.Resolve(schemaDefinition.Parameters, evalCase.Parameters);
        }

        // The context and the first query; each later turn adds the real
        // response of the turn before it and its own query.
        var opening = BuildCaseMessages(evalCase);
        var allRepetitionsPassed = true;
        long inputTokens = 0;
        long outputTokens = 0;

        for (var repetition = 0; repetition < numRepetitions; repetition++)
        {
            List<ChatMessage> conversation = [.. opening];
            var outcomes = new List<TurnOutcome>(turns.Count);

            for (var turn = 0; turn < turns.Count; turn++)
            {
                if (turn > 0)
                {
                    if (await context.IsCancelledAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return (false, inputTokens, outputTokens, true);
                    }

                    conversation.Add(new ChatMessage(ChatRole.User, turns[turn].Query));
                }

                var outcome = await RunTurnAsync(
                    evalRun,
                    evalCase,
                    turn,
                    turns[turn],
                    [.. conversation],
                    multiTurn: turns.Count > 1,
                    new TraconRunOptions
                    {
                        RunId = TraconId.NewId(),
                        Kind = RunKind.Eval,

                        // The case run measures the PINNED version; without
                        // this its row fell back to the descriptor's version.
                        AgentVersion = agentVersion,
                        ParameterValues = boundValues,
                    },
                    agent,
                    evaluator,
                    evalName,
                    cancellationToken).ConfigureAwait(false);

                outcomes.Add(outcome);
                inputTokens += outcome.InputTokens;
                outputTokens += outcome.OutputTokens;

                // A turn whose run failed or stopped at an approval has no
                // answer to carry into the next one. A failed check does not
                // end the conversation.
                if (outcome.Response is not { } response)
                {
                    break;
                }

                conversation.AddRange(response);
            }

            var result = CaseResult(evalRun, evalCase, turns.Count, outcomes);

            if (!result.Passed)
            {
                allRepetitionsPassed = false;
            }

            await evalStore.RecordCaseResultAsync(result, cancellationToken).ConfigureAwait(false);
        }

        return (allRepetitionsPassed, inputTokens, outputTokens, false);
    }

    /// <summary>One turn's run and judgement.</summary>
    /// <param name="Turn">The position of the turn in the case, from 0.</param>
    /// <param name="RunId">The run of the turn.</param>
    /// <param name="Passed">Whether the turn passed every check.</param>
    /// <param name="Output">The text answered; <see langword="null"/> when the run gave no answer to judge.</param>
    /// <param name="Scores">The check results; unset when the turn was not judged.</param>
    /// <param name="FailureReason">Why the turn failed.</param>
    /// <param name="Response">The response messages the next turn carries; <see langword="null"/> ends the case.</param>
    /// <param name="InputTokens">The input tokens the run spent.</param>
    /// <param name="OutputTokens">The output tokens the run spent.</param>
    private sealed record TurnOutcome(
        int Turn,
        Guid RunId,
        bool Passed,
        string? Output,
        JsonElement Scores,
        string? FailureReason,
        IReadOnlyList<ChatMessage>? Response,
        long InputTokens,
        long OutputTokens);

    private async ValueTask<TurnOutcome> RunTurnAsync(
        EvalRun evalRun,
        EvalCase evalCase,
        int position,
        EvalCaseTurn turn,
        List<ChatMessage> messages,
        bool multiTurn,
        TraconRunOptions options,
        AIAgent agent,
        IAgentEvaluator evaluator,
        string evalName,
        CancellationToken cancellationToken)
    {
        var runId = options.RunId!.Value;
        AgentResponse response;

        try
        {
            response = await agent
                .RunAsync(messages, session: null, options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (OperationCancellation.IsFailure(exception, cancellationToken))
        {
            var correlationId = SafeErrorText.NewCorrelationId();

            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Eval case {CaseId} failed. (ref: {CorrelationId})", evalCase.Id, correlationId);
            }

            return new TurnOutcome(
                position, runId, false, null, default, SafeErrorText.ForPersistence(exception, correlationId), null, 0, 0);
        }

        var inputTokens = response.Usage?.InputTokenCount ?? 0;
        var outputTokens = response.Usage?.OutputTokenCount ?? 0;

        // A case runs without a session, so an approval it stops at can
        // never be answered. The case fails without being judged, and its run
        // is closed instead of waiting forever.
        if (SessionlessApprovalRun.StoppedAtApproval(response.Messages))
        {
            await SessionlessApprovalRun
                .CloseAsFailedAsync(_closure, runId, evalRun.TenantId, logger, cancellationToken)
                .ConfigureAwait(false);

            return new TurnOutcome(
                position, runId, false, null, default, SessionlessApprovalRun.Message, null, inputTokens, outputTokens);
        }

        List<ChatMessage> answered = [.. response.Messages];

        // The evaluator keeps getting the context as well: a groundedness
        // style check judges the answer against that reference text. A turn of
        // a multi-turn case carries the whole conversation through it, the way
        // MAF's per-turn items do.
        var evalItem = new EvalItem(turn.Query, response.Text, multiTurn ? [.. messages, .. answered] : answered)
        {
            ExpectedOutput = turn.ExpectedOutput,
            Context = evalCase.Context,
        };

        if (multiTurn)
        {
            EvalTurnResponse.AttachWithHistory(evalItem, answered);
        }
        else
        {
            EvalTurnResponse.Attach(evalItem, answered);
        }

        // The expected tool calls reach the item in two forms: MAF's, for an
        // evaluator a consumer registers, and the exact one the built-in
        // toolCallArgsMatch check compares by JSON meaning.
        ToolCallArgumentsCheck.Attach(evalItem, turn.ExpectedToolCalls);

        var results = await evaluator.EvaluateAsync([evalItem], evalName, cancellationToken).ConfigureAwait(false);

        // 🚨 AgentEvaluationResults.DetailedItems stays empty (populated only by
        // reporting backends, measured); the single source of truth is
        // Items[0].Metrics - since the batch size is 1, it carries all of
        // this turn's check results.
        var metrics = results.Items is [var evaluationResult, ..]
            ? evaluationResult.Metrics
            : throw new TraconException("The evaluator produced no result.");

        var passed = results.AllPassed;

        return new TurnOutcome(
            position,
            runId,
            passed,
            response.Text,
            SerializeScores(metrics),
            DescribeFailure(passed, metrics),
            answered,
            inputTokens,
            outputTokens);
    }

    /// <summary>
    /// The one result a case repetition records. A single-turn case states its turn's outcome itself; a multi-turn
    /// case lists its turns, and its own fields summarize them (see <see cref="EvalCaseResult"/>).
    /// </summary>
    private static EvalCaseResult CaseResult(EvalRun evalRun, EvalCase evalCase, int turnCount, List<TurnOutcome> outcomes)
    {
        var last = outcomes[^1];

        if (turnCount == 1)
        {
            return new EvalCaseResult
            {
                EvalRunId = evalRun.Id,
                CaseId = evalCase.Id,
                RunId = last.RunId,
                Passed = last.Passed,
                Output = last.Output,
                Scores = last.Scores,
                FailureReason = last.FailureReason,
            };
        }

        var passed = outcomes.Count == turnCount && outcomes.TrueForAll(static outcome => outcome.Passed);

        return new EvalCaseResult
        {
            EvalRunId = evalRun.Id,
            CaseId = evalCase.Id,
            RunId = last.RunId,
            Passed = passed,
            Output = last.Output,
            FailureReason = passed
                ? null
                : string.Join("; ", outcomes
                    .Where(static outcome => !outcome.Passed)
                    .Select(static outcome => string.Create(CultureInfo.InvariantCulture, $"turn {outcome.Turn + 1}: {outcome.FailureReason}"))),
            TurnResults =
            [
                .. outcomes.Select(static outcome => new EvalTurnResult
                {
                    Turn = outcome.Turn,
                    RunId = outcome.RunId,
                    Passed = outcome.Passed,
                    Output = outcome.Output,
                    Scores = outcome.Scores,
                    FailureReason = outcome.FailureReason,
                }),
            ],
        };
    }

    /// <summary>Records a case that is refused before any model call.</summary>
    private ValueTask RecordRefusedCaseAsync(EvalRun evalRun, EvalCase evalCase, string reason, CancellationToken cancellationToken)
        => evalStore.RecordCaseResultAsync(
            new EvalCaseResult
            {
                EvalRunId = evalRun.Id,
                CaseId = evalCase.Id,
                RunId = null,
                Passed = false,
                FailureReason = reason,
            },
            cancellationToken);

    /// <summary>Why the turns of a case cannot run, or <see langword="null"/> when they can.</summary>
    private static string? TurnRuleError(IReadOnlyList<EvalCaseTurn> turns)
    {
        if (turns.Count > EvalCase.MaxTurns)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"A case can have at most {EvalCase.MaxTurns} turns; this one has {turns.Count}.");
        }

        for (var index = 1; index < turns.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(turns[index].Query))
            {
                return string.Create(CultureInfo.InvariantCulture, $"Turn {index + 1} has no query.");
            }
        }

        return null;
    }

    /// <summary>The document name a plain-text <see cref="EvalCase.Context"/> reaches the agent under.</summary>
    internal const string ContextDocumentName = "context";

    // The case used to run as RunAsync(Query) and the context reached
    // the evaluator only. The agent under test never saw the reference text a
    // production run carried, so a promoted case measured a different input
    // than the run it stood for.

    /// <summary>
    /// Builds the messages a case run sends: the case's context through the
    /// document channel, then the query - the order a production run with
    /// documents uses (<c>AgentEndpoints.BuildMessagesAsync</c>).
    /// </summary>
    /// <remarks>
    /// A promoted context holds the run's document blocks verbatim and goes back
    /// as one document each (<see cref="DocumentChannelMessageBuilder.BuildFromText"/>),
    /// so the case repeats the messages the run sent.
    /// </remarks>
    internal static IReadOnlyList<ChatMessage> BuildCaseMessages(EvalCase evalCase)
    {
        ArgumentNullException.ThrowIfNull(evalCase);

        var query = new ChatMessage(ChatRole.User, evalCase.Query);

        return string.IsNullOrWhiteSpace(evalCase.Context)
            ? [query]
            : [.. DocumentChannelMessageBuilder.BuildFromText(evalCase.Context, ContextDocumentName), query];
    }

    private static string? DescribeFailure(bool passed, IDictionary<string, EvaluationMetric> metrics)
    {
        if (passed)
        {
            return null;
        }

        var failing = string.Join(
            "; ",
            metrics.Values
                .Where(static metric => metric.Interpretation?.Failed == true)
                .Select(static metric => metric.Reason is { Length: > 0 } reason ? $"{metric.Name}: {reason}" : metric.Name));

        return failing.Length > 0 ? failing : "A check failed.";
    }

    /// <summary>
    /// Converts check metrics into a <see cref="JsonElement"/> to be written
    /// to the jsonb column.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Written by hand with <c>Utf8JsonWriter</c>; the reflection-based
    /// <c>JsonSerializer.Serialize</c> is not used - since there is no
    /// source-generated context for <c>EvaluationMetric</c>, it would produce
    /// IL2026/IL3050. Library code must stay AOT-compatible. The concrete
    /// metric shape is told apart by pattern matching, never by reflection.
    /// </para>
    /// </remarks>
    internal static JsonElement SerializeScores(IDictionary<string, EvaluationMetric> metrics)
    {
        // 🚨 Metadata is DELIBERATELY NOT written. It is a scope boundary, not
        // an omission: EvaluationMetricExtensions.AddOrUpdateChatMetadata can
        // put model response metadata there, and EvalCaseResult.Scores is
        // served to clients. Context is left out for the same reason -- it
        // carries the evaluator's own input, which can quote the run.
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var metric in metrics.Values)
            {
                writer.WriteStartObject();
                writer.WriteString("name", metric.Name);
                WriteMetricValue(writer, metric);

                if (metric.Interpretation is { } interpretation)
                {
                    writer.WriteBoolean("passed", !interpretation.Failed);
                    writer.WriteString("rating", interpretation.Rating.ToString());
                }
                else
                {
                    writer.WriteNull("passed");
                }

                if (metric.Reason is { Length: > 0 } reason)
                {
                    writer.WriteString("reason", reason);
                }

                WriteDiagnostics(writer, metric);

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        buffer.Position = 0;
        using var document = JsonDocument.Parse(buffer);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Writes the metric's <c>kind</c> and <c>value</c>, matched on the concrete
    /// metric shape.
    /// </summary>
    /// <remarks>
    /// The three shapes are the ones <see cref="RunScoreKind"/> is aligned with.
    /// A metric of an unknown shape gets a <c>kind</c> and no <c>value</c>
    /// rather than being dropped silently, so a new shape is visible in the
    /// stored result instead of vanishing from it.
    /// </remarks>
    private static void WriteMetricValue(Utf8JsonWriter writer, EvaluationMetric metric)
    {
        switch (metric)
        {
            case BooleanMetric { Value: { } boolean }:
                writer.WriteString("kind", "boolean");
                writer.WriteBoolean("value", boolean);
                break;

            case BooleanMetric:
                writer.WriteString("kind", "boolean");
                writer.WriteNull("value");
                break;

            case NumericMetric { Value: { } number }:
                writer.WriteString("kind", "numeric");
                writer.WriteNumber("value", number);
                break;

            case NumericMetric:
                writer.WriteString("kind", "numeric");
                writer.WriteNull("value");
                break;

            case StringMetric { Value: { } text }:
                writer.WriteString("kind", "string");
                writer.WriteString("value", text);
                break;

            case StringMetric:
                writer.WriteString("kind", "string");
                writer.WriteNull("value");
                break;

            default:
                writer.WriteString("kind", "unknown");
                break;
        }
    }

    /// <summary>Writes the metric's diagnostics, if it carries any.</summary>
    private static void WriteDiagnostics(Utf8JsonWriter writer, EvaluationMetric metric)
    {
        if (metric.Diagnostics is not { Count: > 0 } diagnostics)
        {
            return;
        }

        writer.WriteStartArray("diagnostics");

        foreach (var diagnostic in diagnostics)
        {
            writer.WriteStartObject();
            writer.WriteString("severity", diagnostic.Severity.ToString());
            writer.WriteString("message", diagnostic.Message);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
