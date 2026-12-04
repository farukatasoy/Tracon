using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// Runs workflows and writes every execution to a <c>runs</c> row.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A workflow execution is a run.</strong> It opens its own <c>runs</c>
/// row (<see cref="RunKind.Workflow"/>), and every agent called inside it
/// attaches below that row through the <c>parent_run_id</c> mechanism from
/// mechanism. The waterfall view is therefore drawn correctly with no extra code.
/// </para>
/// <para>
/// <strong>The run scope is written again before every
/// <c>MoveNextAsync</c>.</strong> The scope lives in an <c>AsyncLocal</c>, and an
/// assignment inside an async iterator body does not cross the
/// <c>yield return</c> boundary: the <c>ExecutionContext</c> is restored when the
/// call returns to the driver.; it also holds for workflow
/// execution, because executors run exactly inside that pump. When the scope is
/// lost, nested agent calls are rejected with "run recording is closed" and
/// checkpoints are written with no tenant.
/// </para>
/// <para>
/// <strong>Execution needs a <c>TurnToken</c>.</strong> Measured:
/// when the token is not sent, the graph only <em>swallows</em> the incoming
/// messages, turns <c>Idle</c> after the first super-step, and no agent speaks.
/// This behaviour is not written in the MAF documentation.
/// </para>
/// </remarks>
internal sealed partial class WorkflowRunner : IWorkflowRunner, IDisposable
{
    private static readonly ActivitySource ActivitySource = new(TraconDiagnostics.ActivitySourceName);

    private readonly WorkflowCatalog _catalog;
    private readonly RunRecordingServices _services;
    private readonly WorkflowRunErrors _errors;
    private readonly WorkflowRequestReader _reader;
    private readonly WorkflowResumePlanner _planner;
    private readonly WorkflowParameterBinder _binder;
    private readonly IWorkflowCheckpointStore _checkpointStore;
    private readonly IOptions<TraconWorkflowOptions> _options;
    private readonly IOptions<TraconOptions> _traconOptions;
    private readonly ILogger<WorkflowRunner> _logger;
    private readonly SlotPool _concurrency;
    private readonly TenantSlotLimiter? _tenantSlots;
    private readonly IWorkflowResponseStore? _responses;
    private readonly IWorkflowRequestStore? _requests;
    private readonly WorkflowAgentCache? _agentCache;

    /// <summary>Creates a new runner.</summary>
    /// <param name="catalog">The workflow catalog.</param>
    /// <param name="checkpointStore">The checkpoint store.</param>
    /// <param name="options">The workflow settings.</param>
    /// <param name="traconOptions">The general Tracon settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="services">
    /// The services and settings every recorder of a run shares: the run store, the tenant context, the time
    /// source, the metrics and the span collector, the quota counter, the cancellation registry, the attribution
    /// context, the event observers, the error classifier, the webhook publisher, the input store, the tool
    /// approval presenter and the reconciliation settings. A member that is <see langword="null"/> switches its
    /// feature off, the same rule the agent run path follows (<see cref="RunRecordingServices"/>). A runner built
    /// with no reconciliation settings writes the first heartbeat of a run that waits for a slot at once.
    /// </param>
    /// <param name="parameterFactory">
    /// Looks up the participants' definitions for the start-of-run coverage check
    /// and applies the configured value length limit. When <see langword="null"/>
    /// the coverage check is skipped.
    /// </param>
    /// <param name="responseStore">
    /// Where a run that answers a request records that it handed the answer over. When
    /// <see langword="null"/> nothing is recorded, and an answer whose run fails after the hand-over
    /// can be given again.
    /// </param>
    /// <param name="requestStore">
    /// The inbox of the requests a run waits on. When <see langword="null"/> a run that waits writes no
    /// row: the tenant-wide list stays empty, no request expires, and a request carries no expiry.
    /// </param>
    /// <param name="agentCache">
    /// The agent wrappers of the workflows, which name the agent behind an executor id. When <see langword="null"/> a
    /// tool approval request does not name the agent that asked, and an approval of it cannot be remembered.
    /// </param>
    /// <exception cref="ArgumentNullException">One of the required dependencies is <see langword="null"/>.</exception>
    public WorkflowRunner(
        WorkflowCatalog catalog,
        IWorkflowCheckpointStore checkpointStore,
        IOptions<TraconWorkflowOptions> options,
        IOptions<TraconOptions> traconOptions,
        ILogger<WorkflowRunner> logger,
        RunRecordingServices services,
        ParameterizedAgentFactory? parameterFactory = null,
        IWorkflowResponseStore? responseStore = null,
        IWorkflowRequestStore? requestStore = null,
        WorkflowAgentCache? agentCache = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(checkpointStore);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(traconOptions);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(services);

        _catalog = catalog;
        _services = services;
        _checkpointStore = checkpointStore;
        _options = options;
        _traconOptions = traconOptions;
        _logger = logger;
        _errors = new WorkflowRunErrors(logger, services.ErrorClassifier);
        _reader = new WorkflowRequestReader(services.RunStore, services.TenantContext, requestStore, logger);
        _binder = new WorkflowParameterBinder(parameterFactory, services, traconOptions, logger);
        _planner = new WorkflowResumePlanner(_reader, catalog, checkpointStore, services.RunInputStore, services.TenantContext);
        _concurrency = new SlotPool(Math.Max(options.Value.MaxConcurrentRuns, 1));
        _tenantSlots = options.Value.MaxConcurrentRunsPerTenant is { } perTenant ? new TenantSlotLimiter(perTenant) : null;
        _responses = responseStore;
        _requests = requestStore;
        _agentCache = agentCache;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WorkflowDescriptor>> ListAsync(CancellationToken cancellationToken = default)
        => _catalog.ListAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<WorkflowDescriptor?> GetAsync(string name, CancellationToken cancellationToken = default)
        => _catalog.GetAsync(name, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<WorkflowGraph?> GetGraphAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var workflow = await _catalog.ResolveAsync(name, cancellationToken).ConfigureAwait(false);

        return workflow is null ? null : WorkflowGraphReader.Read(name, workflow);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WorkflowPendingRequest>> ListPendingRequestsAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
        => _reader.ListPendingRequestsAsync(runId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WorkflowPendingRequest>> ListRequestsAsync(
        WorkflowRequestQuery query,
        CancellationToken cancellationToken = default)
        => _reader.ListRequestsAsync(query, cancellationToken);

    /// <inheritdoc />
    public async IAsyncEnumerable<RunEvent> RespondStreamingAsync(
        WorkflowRespondRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var execution = await _planner.PrepareResponseAsync(request, cancellationToken).ConfigureAwait(false);

        await foreach (var runEvent in ExecuteAsync(execution, cancellationToken).ConfigureAwait(false))
        {
            yield return runEvent;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The request is read as the waiting run recorded it, in its
    /// <see cref="RunEventType.WorkflowRequest"/> event: the checkpoint is not opened and
    /// no graph is built. <see cref="WorkflowResponseFactory.Check"/> applies the rule
    /// <see cref="WorkflowResponseFactory.Create"/> applies to the republished request.
    /// </remarks>
    public async ValueTask<string?> ValidateResponseAsync(
        WorkflowRespondRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return null;
        }

        var record = await _services.RunStore.GetRunAsync(request.RunId, cancellationToken).ConfigureAwait(false);

        // Missing, another tenant's, not a workflow, not waiting: RespondStreamingAsync
        // answers each with the message it always gave. There is no request to judge.
        if (record is null ||
            !string.Equals(record.TenantId, _services.TenantContext.TenantId, StringComparison.Ordinal) ||
            record.Kind != RunKind.Workflow ||
            record.Status != RunStatus.AwaitingInput)
        {
            return null;
        }

        await foreach (var runEvent in _services.RunStore
                           .ReadEventsAsync(request.RunId, 0, cancellationToken)
                           .ConfigureAwait(false))
        {
            if (runEvent.Type == RunEventType.WorkflowRequest &&
                WorkflowRequestDescriptor.ReadRecorded(runEvent) is { } recorded &&
                string.Equals(recorded.RequestId, request.RequestId, StringComparison.Ordinal))
            {
                return WorkflowResponseFactory.Check(
                    recorded,
                    new WorkflowAnswer(request.RequestId, request.Approved, request.Text, request.Json, request.Remember));
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// This MUST be an <c>async IAsyncEnumerable</c> iterator —
    /// <see cref="WorkflowSessionId.Require"/> throws
    /// <see cref="TraconException"/> for an invalid <c>sessionId</c>. When
    /// that call stays outside the iterator BODY (in a synchronous helper
    /// method), the exception NEVER passes through the <c>catch</c> block in the
    /// <c>await foreach</c> of <c>WorkflowEventStream</c> (the SSE writer in
    /// <c>Tracon.AspNetCore</c>) and falls straight into the global
    /// <c>ExceptionHandlerMiddleware</c> of ASP.NET — instead of an SSE
    /// <c>event: error</c> the client gets a bare <c>HTTP 500</c> that carries no
    /// diagnostic information.
    /// </remarks>
    public async IAsyncEnumerable<RunEvent> RunStreamingAsync(
        WorkflowRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Refused here, in the iterator's own body, like the session id below: a label set over its limits is never
        // trimmed, and the refusal reaches the consumer's first MoveNextAsync with no run opened.
        if (RunLabels.ValidateLabels(request.Labels) is { } labelProblem)
        {
            throw new TraconException(
                $"The labels of the workflow run were not accepted: {labelProblem} The run was not started; labels are never trimmed to fit.");
        }

        var execution = new WorkflowExecution
        {
            WorkflowName = request.WorkflowName,
            RunId = request.RunId ?? TraconId.NewId(),
            SessionId = WorkflowSessionId.Require(request.SessionId),
            Message = request.Message,
            ResumeFrom = null,
            Parameters = request.Parameters,
            Labels = request.Labels is { Count: > 0 } ? RunLabels.Freeze(request.Labels) : null,
            DefinitionVersion = request.DefinitionVersion,

            // A queued run, or a recovery's continuation that starts the work again, arrives under an id whose row
            // is already open and may already name the run it continues.
            RowMayBeOpen = request.RunId is not null,
        };

        await foreach (var runEvent in ExecuteAsync(execution, cancellationToken).ConfigureAwait(false))
        {
            yield return runEvent;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RunEvent> ResumeStreamingAsync(
        WorkflowResumeRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var execution = await _planner.PrepareResumeAsync(request, cancellationToken).ConfigureAwait(false);

        await foreach (var runEvent in ExecuteAsync(execution, cancellationToken).ConfigureAwait(false))
        {
            yield return runEvent;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A run still in flight keeps its slot and gives it back when it ends: the pool disposes its semaphore with the
    /// last slot. A semaphore disposed here made that give-back throw from the <c>finally</c> that also closes the
    /// run, and the run was left at <c>Running</c>.
    /// </remarks>
    public void Dispose() => _concurrency.Dispose();

    /// <summary>
    /// Reads what the runs this execution continues already spent, and the run its row must name as the one it continues.
    /// </summary>
    /// <param name="execution">The execution.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The carry-over for the budget (empty for a new run), and the run to record as the one this run
    /// continues (<see langword="null"/> when the row names it already, or when this run continues none).
    /// </returns>
    /// <remarks>
    /// <para>
    /// A row opened before the run starts names what it continues, and that name is the more exact one: a
    /// recovery opens its continuation with a link to the interrupted run, while the checkpoint it resumes from
    /// may belong to an earlier run of the chain. The chain is read from the row's link first, and a link
    /// the row has is never overwritten. A resume whose row names nothing records its source.
    /// </para>
    /// <para>
    /// A new run costs nothing here: it has no source and no row.
    /// </para>
    /// </remarks>
    private async ValueTask<(BudgetCarryOver CarryOver, Guid? Continues)> ReadContinuationAsync(
        WorkflowExecution execution,
        CancellationToken cancellationToken)
    {
        if (execution.SourceRunId is null && !execution.RowMayBeOpen)
        {
            return (BudgetCarryOver.None, null);
        }

        var opened = execution.RowMayBeOpen
            ? await _services.RunStore.GetRunAsync(execution.RunId, cancellationToken).ConfigureAwait(false)
            : null;

        var continuesFrom = opened?.ContinuedFromRunId ?? execution.SourceRunId;
        var records = execution.RecordsContinuation && opened?.ContinuedFromRunId is null ? execution.SourceRunId : null;

        if (continuesFrom is not { } source)
        {
            return (BudgetCarryOver.None, records);
        }

        var carryOver = await BudgetLineage
            .ReadAsync(_services.RunStore, source, _services.TenantContext.TenantId, _traconOptions.Value.Pricing.Currency, _services.TimeProvider, _logger, cancellationToken)
            .ConfigureAwait(false);

        return (carryOver, records);
    }

    private async IAsyncEnumerable<RunEvent> ExecuteAsync(
        WorkflowExecution execution,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!_options.Value.Enabled)
        {
            throw new TraconException(
                "Workflow execution is disabled. Enable the 'Tracon:Workflows:Enabled' setting.");
        }

        var settings = _options.Value;

        // Timeout and cancellation merge into a single token: even when the client
        // drops the connection, the server-side execution must not run forever.
        // Armed with the installation's value now, when the run starts; a definition
        // that sets its own re-arms the same source from this moment once it
        // is read, so the deadline still counts from the start of the run.
        using var timeout = new CancellationTokenSource(settings.RunTimeout, _services.TimeProvider);
        var deadline = new RunDeadline(timeout, _services.TimeProvider.GetTimestamp(), settings.RunTimeout, cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        // The workflow row is the root of its own tree (RunId == RootRunId): an
        // external cancellation (POST /api/runs/{id}/cancel) triggers this source,
        // and the agent runs below the same RootRunId are canceled too.
        using var cancellationRegistration = _services.CancellationRegistry?.Register(
            execution.RunId,
            execution.RunId,
            _services.TenantContext.TenantId,
            linked);

        // 🚨 The concurrency slot is taken INSIDE RunGuardedAsync, after the run
        // row is open, not here. Waiting here made the slot wait the one stretch
        // of a run with no row: a run whose deadline passed while it queued
        // ended with an OperationCanceledException before its first event, the
        // stream closed without a closing frame, and the run id the endpoint had
        // already announced pointed at nothing.
        await foreach (var runEvent in RunGuardedAsync(execution, settings, deadline, linked).ConfigureAwait(false))
        {
            yield return runEvent;
        }
    }

    /// <summary>
    /// Whether another run of the same session still needs the session's
    /// checkpoints: one waiting for a human, or one still running.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The checkpoint store deletes per SESSION, and an answer run
    /// shares its source run's session. When the answer run finished — even
    /// as Failed, after a wrong answer — the cleanup deleted the source run's
    /// checkpoints, and the request it still listed as pending could never be
    /// answered again, although a waiting run's checkpoints are meant to be kept.
    /// </para>
    /// <para>
    /// A store that cannot answer counts as "yes": cleanup is optional, a
    /// deleted checkpoint is not.
    /// </para>
    /// <para>
    /// <see cref="RunStatus.Queued"/> counts as open too: a run that waits for a
    /// concurrency slot is <c>Queued</c> and was <c>Running</c> before, and an answer or a resume
    /// that is queued reads the session's checkpoints as soon as it starts.
    /// </para>
    /// </remarks>
    private static readonly RunStatus[] SessionOpenStatuses = [RunStatus.AwaitingInput, RunStatus.Running, RunStatus.Queued];
}
