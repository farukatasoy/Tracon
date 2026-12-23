using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>Why an eval run was not started.</summary>
internal enum EvalRunRefusal
{
    /// <summary>The payload is not an object with a <c>suiteName</c>.</summary>
    InvalidPayload,

    /// <summary>The tenant has no suite of that name.</summary>
    SuiteNotFound,

    /// <summary>A version was asked for an agent of a source that keeps no version history: a code agent, for example.</summary>
    VersionNotSelectable,

    /// <summary>The agent has no such version.</summary>
    VersionNotFound,

    /// <summary>A model was asked for an agent that has no definition Tracon compiles, so its model cannot be changed.</summary>
    ModelNotSelectable,

    /// <summary>The suite has no cases.</summary>
    NoCases,

    /// <summary>The suite has more cases than one job may carry.</summary>
    TooManyCases,

    /// <summary>The requested repetition count exceeds the allowed maximum.</summary>
    TooManyRepetitions,
}

/// <summary>What <see cref="EvalRunStarter.StartAsync"/> did.</summary>
/// <param name="Run">The open run, written before its job; <see langword="null"/> when the run was not started.</param>
/// <param name="Job">The queued job; <see langword="null"/> when the run was not started.</param>
/// <param name="Refusal">Why the run was not started; <see langword="null"/> when it was.</param>
/// <param name="Detail">The refusal in words, for a person; <see langword="null"/> when the run was started.</param>
internal sealed record EvalRunStart(EvalRun? Run, JobRecord? Job, EvalRunRefusal? Refusal, string? Detail)
{
    /// <summary>A start that was refused.</summary>
    public static EvalRunStart Refused(EvalRunRefusal refusal, string detail) => new(null, null, refusal, detail);
}

/// <summary>
/// Starts an eval run: opens its <see cref="EvalRunStatus.Pending"/> row, then queues its job with one item per case of the
/// suite. Every way an eval run starts goes through here: the eval run endpoint, a schedule's trigger endpoint and a
/// schedule's cron firing.
/// </summary>
/// <remarks>
/// <para>
/// The row is written BEFORE its job. A worker can lease the job the moment it is queued; written after it, the row was
/// missing for a job the worker failed before its handler (nothing to close, so it stayed Pending for ever) and for a
/// handler that read it. A row write that fails leaves no job behind.
/// </para>
/// <para>
/// A schedule's payload is the payload the eval run endpoint writes on its job. Before this starter, a schedule queued the
/// job with that payload as its only item and opened no row: the handler found no row and failed the job, and with a row
/// the single item was no case, so no case ran.
/// </para>
/// <para>
/// The agent's version and its definition are read through the agent sources (<see cref="AgentDefinitionLookup"/>), as the
/// job reads them, and the sources read the tenant from the ambient context: a caller outside a request (the cron firing) opens the
/// schedule's tenant scope in its own body first.
/// </para>
/// </remarks>
internal static class EvalRunStarter
{
    /// <summary>Maximum number of repetitions allowed for a single eval run.</summary>
    internal const int MaxRepetitions = 100;
    /// <summary>Starts an eval run, or says why it did not.</summary>
    /// <param name="tenantId">The tenant the run belongs to.</param>
    /// <param name="payload">The run's payload; <see langword="null"/> when the caller's payload could not be read.</param>
    /// <param name="userId">
    /// The user the case runs are attributed to: the caller of the eval run endpoint or of a trigger, or the user a schedule
    /// records. Written into the job over any user <paramref name="payload"/> names; <see langword="null"/> for none. The
    /// payload's labels are kept.
    /// </param>
    /// <param name="scheduleId">The schedule the run was fired from; <see langword="null"/> for none.</param>
    /// <param name="lane">The lane the job is queued under; <see langword="null"/> for <see cref="JobLanes.Default"/>.</param>
    /// <param name="scheduledFor">When the job is due; <see langword="null"/> for now.</param>
    /// <param name="evalStore">The store the run's row is written to.</param>
    /// <param name="jobStore">The queue.</param>
    /// <param name="lookup">
    /// Tells whether the agent has the version the run names, and finds the definition a run that names a model changes.
    /// </param>
    /// <param name="maxItemsPerJob">The most items one job may carry (<see cref="TraconSchedulingOptions.MaxItemsPerJob"/>).</param>
    /// <param name="clock">Stamps the row and the job.</param>
    /// <param name="logger">Logs a row that could not be closed after a failed write.</param>
    /// <param name="cancellationToken">The cancellation token for the reads and the writes. A close after a failed write does not observe it.</param>
    /// <param name="callWithBudget">Optional per-store-call budget wrapper supplied by the scheduler.</param>
    /// <returns>The run and its job, or the refusal.</returns>
    /// <remarks>
    /// A store error is thrown on. If the row write failed, the row (if the store wrote it after all) is closed
    /// <see cref="EvalRunStatus.Failed"/> first; if the enqueue failed and no job was stored, <see cref="EvalRunPlaceholder"/>
    /// closes it. An agent source that fails while the version or the definition is looked up is thrown on too: it says
    /// nothing about the agent, so it is no refusal.
    /// </remarks>
    public static async ValueTask<EvalRunStart> StartAsync(
        string tenantId,
        EvalJobPayload? payload,
        string? userId,
        Guid? scheduleId,
        string? lane,
        DateTimeOffset? scheduledFor,
        IEvalStore evalStore,
        IJobStore jobStore,
        AgentDefinitionLookup lookup,
        int maxItemsPerJob,
        TimeProvider clock,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<Func<CancellationToken, ValueTask<object?>>, ValueTask<object?>>? callWithBudget = null)
    {
        ArgumentNullException.ThrowIfNull(evalStore);
        ArgumentNullException.ThrowIfNull(jobStore);
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);

        if (payload is null || string.IsNullOrWhiteSpace(payload.SuiteName))
        {
            return EvalRunStart.Refused(EvalRunRefusal.InvalidPayload, EvalJobPayload.MissingSuiteName);
        }

        if (payload.NumRepetitions is > MaxRepetitions)
        {
            return EvalRunStart.Refused(
                EvalRunRefusal.TooManyRepetitions,
                $"At most {MaxRepetitions} repetitions are supported; received {payload.NumRepetitions}.");
        }

        var suite = await CallAsync(ct => evalStore.GetSuiteAsync(tenantId, payload.SuiteName, ct), callWithBudget, cancellationToken).ConfigureAwait(false);

        if (suite is null)
        {
            return EvalRunStart.Refused(EvalRunRefusal.SuiteNotFound, $"There is no eval suite named '{payload.SuiteName}'.");
        }

        if (payload.AgentVersion is { } requestedVersion)
        {
            var (versioned, answer) = await CallAsync(
                    ct => lookup.FindVersionAsync(suite.AgentName, requestedVersion, ct), callWithBudget, cancellationToken)
                .ConfigureAwait(false);

            if (answer == PinnedVersionAnswer.NoHistory)
            {
                return EvalRunStart.Refused(
                    EvalRunRefusal.VersionNotSelectable,
                    versioned.Origin == AgentDefinitionOrigin.Code
                        ? $"'{suite.AgentName}' is defined in code and has no version history."
                        : $"'{suite.AgentName}' comes from the agent source '{versioned.SourceName}' and has no version history.");
            }

            if (answer == PinnedVersionAnswer.Missing)
            {
                return EvalRunStart.Refused(
                    EvalRunRefusal.VersionNotFound,
                    $"Agent '{suite.AgentName}' has no version {requestedVersion}.");
            }
        }

        // Refused here rather than in the job: the run would otherwise record a model its cases never called.
        if (payload.MeasuredModel is not null)
        {
            var found = await CallAsync(
                    ct => lookup.FindAsync(suite.AgentName, payload.AgentVersion, ct), callWithBudget, cancellationToken)
                .ConfigureAwait(false);

            // A source that could not be read is not an agent without a definition: the caller asks again.
            found.ThrowIfSourceFailed();

            if (found.Definition is null)
            {
                return EvalRunStart.Refused(
                    EvalRunRefusal.ModelNotSelectable,
                    found.Held
                        ? $"'{suite.AgentName}' has no definition Tracon compiles (a factory agent or an agent source's " +
                          "own), so its model cannot be changed. Run the suite without 'modelId'."
                        : $"There is no agent named '{suite.AgentName}', so 'modelId' cannot be applied to it.");
            }
        }

        var cases = await CallAsync(ct => evalStore.ListCasesAsync(suite.Id, ct), callWithBudget, cancellationToken).ConfigureAwait(false);

        if (cases.Count == 0)
        {
            return EvalRunStart.Refused(EvalRunRefusal.NoCases, $"Suite '{suite.Name}' has no cases.");
        }

        if (cases.Count > maxItemsPerJob)
        {
            return EvalRunStart.Refused(
                EvalRunRefusal.TooManyCases,
                $"The suite has {cases.Count} cases; at most {maxItemsPerJob} are supported.");
        }

        var items = cases.Select(static evalCase => evalCase.Id.ToString()).ToArray();
        var now = clock.GetUtcNow();
        var jobId = TraconId.NewId();

        var opened = new EvalRun
        {
            Id = TraconId.NewId(),
            TenantId = tenantId,
            SuiteId = suite.Id,
            JobId = jobId,
            Status = EvalRunStatus.Pending,
            Total = items.Length,
            StartedAt = now,
        };

        EvalRun run;

        try
        {
            run = await CallAsync(ct => evalStore.CreateRunAsync(opened, ct), callWithBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A write that failed after the store committed it (the reply was lost, the caller hung up) would leave a row no
            // job will ever close. No job is queued: the row, if it is there, is closed as failed; if it is not, this does
            // nothing. A failure here is logged and the write's own exception goes on.
            await CloseUnqueuedRunAsync(evalStore, opened, clock, logger).ConfigureAwait(false);

            throw;
        }

        // A queue that refuses the job closes the row above as failed.
        var job = await CallAsync(
            ct => EvalRunPlaceholder.EnqueueAsync(
                jobStore,
                evalStore,
                new JobRecord
                {
                    Id = jobId,
                    TenantId = tenantId,
                    ScheduleId = scheduleId,
                    HandlerKey = JobHandlerKeys.Eval,
                    Lane = lane ?? JobLanes.Default,
                    TargetName = suite.AgentName,
                    Status = JobStatus.Pending,
                    Payload = (payload with { SuiteName = suite.Name, UserId = userId }).Write(),
                    ScheduledFor = scheduledFor ?? now,
                    CreatedAt = now,
                },
                items,
                run,
                clock,
                logger,
                ct),
            callWithBudget,
            cancellationToken).ConfigureAwait(false);

        return new EvalRunStart(run, job, Refusal: null, Detail: null);
    }

    private static async ValueTask<T> CallAsync<T>(
        Func<CancellationToken, ValueTask<T>> call,
        Func<Func<CancellationToken, ValueTask<object?>>, ValueTask<object?>>? callWithBudget,
        CancellationToken cancellationToken)
    {
        if (callWithBudget is null)
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }

        var result = await callWithBudget(async ct => await call(ct).ConfigureAwait(false)).ConfigureAwait(false);
        return (T)result!;
    }

    private static async Task CloseUnqueuedRunAsync(IEvalStore evalStore, EvalRun run, TimeProvider clock, ILogger logger)
    {
        try
        {
            if (await evalStore.GetRunAsync(run.TenantId, run.Id, CancellationToken.None).ConfigureAwait(false) is not { Status: EvalRunStatus.Pending })
            {
                return;
            }

            var closed = await evalStore.CompleteRunAsync(
                new EvalRunCompletion
                {
                    EvalRunId = run.Id,
                    Status = EvalRunStatus.Failed,
                    CompletedAt = clock.GetUtcNow(),
                    Total = run.Total,
                    Passed = 0,
                    Failed = run.Total,
                },
                CancellationToken.None).ConfigureAwait(false);

            if (!closed && logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Eval run {EvalRunId} was closed by another writer before its failed write could close it.", run.Id);
            }
        }
        catch (Exception closeException)
        {
            logger.LogWarning(
                closeException,
                "Eval run {EvalRunId} could not be checked or closed after its write failed; no job was queued for it.",
                run.Id);
        }
    }
}
