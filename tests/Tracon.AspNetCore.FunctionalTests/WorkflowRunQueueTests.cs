using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A workflow run queued from host code: no HTTP request, the same row, the same job and the same worker as
/// <c>Prefer: respond-async</c>.
/// </summary>
/// <remarks>
/// Every case calls <see cref="IWorkflowRunQueue"/> from the host's own service provider, the way a domain event
/// handler does, and reads the result from the stores. The cases run through the real container, the real job worker and
/// the real handler, because the boundary is the store (the queued row, the job under the same id) and the DI factory that
/// builds the service.
/// </remarks>
public sealed class WorkflowRunQueueTests
{
    [Fact]
    public async Task A_run_queued_from_host_code_opens_a_queued_row_and_a_job_under_the_same_id()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7" });

        queued.JobId.ShouldBe(queued.RunId, "the job id is the run id, so the run is cancelled from the queue");
        queued.SessionId.ShouldNotBeNullOrWhiteSpace("a session is fixed now, so a recovery finds its checkpoints under it");

        var row = (await RunAsync(host, queued.RunId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Queued, "a reader sees the run before a worker leases the job");
        row.Kind.ShouldBe(RunKind.Workflow);
        row.WorkflowName.ShouldBe(Recoverable);
        row.AgentName.ShouldBe(Recoverable);
        row.SessionId.ShouldBe(queued.SessionId);

        var job = (await JobAsync(host, queued.RunId)).ShouldNotBeNull();

        job.HandlerKey.ShouldBe(JobHandlerKeys.WorkflowRun);
        job.TargetName.ShouldBe(Recoverable);
        job.Status.ShouldBe(JobStatus.Pending);
        job.Lane.ShouldBe(JobLanes.Default);
        job.Payload.GetProperty("operation").GetString().ShouldBe("run");
        job.Payload.GetProperty("message").GetString().ShouldBe("episode 7");
        job.Payload.GetProperty("sessionId").GetString().ShouldBe(queued.SessionId);
    }

    [Fact]
    public async Task A_run_queued_from_host_code_is_carried_out_by_the_worker_and_completes()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7", SessionId = "production-7" });

        queued.SessionId.ShouldBe("production-7");

        var finished = await WaitForStatusAsync(host, queued.RunId, RunStatus.Completed);

        finished.SessionId.ShouldBe("production-7");
        probe.FirstCalls.ShouldBe(1);
        probe.SecondCalls.ShouldBe(1);
        (await WaitForJobAsync(host, queued.RunId)).Status.ShouldBe(JobStatus.Completed);
    }

    /// <summary>
    /// The queued run is a workflow run under the host's own ambient tenant: the row, the job and a read from another
    /// tenant agree.
    /// </summary>
    [Fact]
    public async Task A_run_is_queued_under_the_ambient_tenant_and_another_tenant_does_not_see_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host, "acme");

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }, tenant: "acme");

        (await RunAsync(host, queued.RunId, "acme")).ShouldNotBeNull().TenantId.ShouldBe("acme");
        (await JobAsync(host, queued.RunId, "acme")).ShouldNotBeNull().TenantId.ShouldBe("acme");

        (await RunAsync(host, queued.RunId, "globex")).ShouldBeNull("another tenant does not see the row");
        (await JobAsync(host, queued.RunId, "globex")).ShouldBeNull("another tenant does not see the job");
        (await JobsOfAsync(host)).ShouldBeEmpty("nothing is written for the default tenant");
    }

    /// <summary>A call outside any request and any scope runs as the default tenant: it neither fails nor guesses.</summary>
    [Fact]
    public async Task A_call_with_no_ambient_tenant_runs_as_the_hosts_default_tenant()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });

        (await RunAsync(host, queued.RunId)).ShouldNotBeNull().TenantId.ShouldBe(TenantOf(host));
    }

    /// <summary>Failure mode 3: the same run id twice queues one job and answers with the run the first call wrote.</summary>
    [Fact]
    public async Task A_second_call_with_the_same_run_id_queues_nothing_and_returns_the_run_the_first_wrote()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        var first = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "first", RunId = runId, SessionId = "production-7" });

        // A redelivered event may ask for something else in passing; the id is the key.
        var second = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "second", RunId = runId, SessionId = "other" });

        first.RunId.ShouldBe(runId);
        second.ShouldBe(first);

        (await JobsOfAsync(host)).ShouldHaveSingleItem().Payload.GetProperty("message").GetString().ShouldBe("first");
        (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem().SessionId.ShouldBe("production-7");
    }

    [Fact]
    public async Task A_repeat_of_a_run_that_already_finished_still_queues_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var request = new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Message = "episode 7", RunId = Guid.NewGuid() };
        var first = await EnqueueRunAsync(host, request);

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);
        await WaitForJobAsync(host, first.RunId);

        var repeat = await EnqueueRunAsync(host, request);

        repeat.ShouldBe(first);
        (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed, "the repeat did not reopen the finished run");
        (await JobsOfAsync(host)).ShouldHaveSingleItem();
        probe.SecondCalls.ShouldBe(1, "the work ran once");
    }

    /// <summary>
    /// The repeat check comes first: a call that repeats itself is not refused for the run it queued, even when it asks for
    /// the open-session check.
    /// </summary>
    [Fact]
    public async Task A_repeat_is_not_refused_for_the_session_its_own_first_call_holds()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var request = new WorkflowEnqueueRunRequest
        {
            WorkflowName = Recoverable,
            RunId = Guid.NewGuid(),
            SessionId = "production-7",
            RejectIfSessionActive = true,
        };

        var first = await EnqueueRunAsync(host, request);
        var repeat = await EnqueueRunAsync(host, request);

        repeat.ShouldBe(first);
    }

    /// <summary>
    /// The process stopped between the row and the job: the repeat under the same id writes the job, and the run is carried
    /// out once.
    /// </summary>
    [Fact]
    public async Task A_queued_row_whose_job_was_never_written_gets_its_job_from_the_repeat()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = Recoverable,
                Kind = RunKind.Workflow,
                WorkflowName = Recoverable,
                Status = RunStatus.Queued,
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = TenantOf(host),
                SessionId = "production-7",
                IsStreaming = true,
            });

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RunId = runId });

        queued.SessionId.ShouldBe("production-7", "the row's session stands");

        await WaitForStatusAsync(host, runId, RunStatus.Completed);
        (await JobsOfAsync(host)).ShouldHaveSingleItem().Id.ShouldBe(runId);
        probe.SecondCalls.ShouldBe(1);
    }

    /// <summary>A run id that names a run somebody else started is refused: a job under it would run work twice.</summary>
    [Fact]
    public async Task A_run_id_that_names_another_run_is_refused_and_that_run_is_left_alone()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = Recoverable,
                Kind = RunKind.Workflow,
                WorkflowName = Recoverable,
                Status = RunStatus.Running,
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = TenantOf(host),
                SessionId = "streamed",
                IsStreaming = true,
            });

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RunId = runId }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await RunAsync(host, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Running);
    }

    [Fact]
    public async Task The_jobs_time_limit_comes_from_the_request()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, MaxDuration = TimeSpan.FromMinutes(7) });

        (await JobAsync(host, queued.RunId)).ShouldNotBeNull().MaxDuration.ShouldBe(TimeSpan.FromMinutes(7));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_time_limit_the_jobs_timer_cannot_take_is_refused_before_anything_is_written(int seconds)
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, MaxDuration = TimeSpan.FromSeconds(seconds) }));

        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    /// <summary>
    /// Failure mode: every refusal comes before the first write. Nothing is left that a worker, a reader or a retention
    /// sweep has to explain.
    /// </summary>
    [Fact]
    public async Task A_workflow_that_does_not_exist_is_refused_with_no_row_and_no_job()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = "no-such-workflow" }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.NotFound);
        refused.Message.ShouldContain("no-such-workflow", Case.Sensitive);
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Parameters_that_do_not_fit_the_schema_are_refused_by_name_with_no_row_and_no_job()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<TraconParameterException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest
                {
                    WorkflowName = Recoverable,
                    Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["colour"] = "red-and-secret" },
                }));

        refused.UnknownParameters.ShouldBe(["colour"]);
        refused.Message.ShouldNotContain("red-and-secret", Case.Sensitive, "a value is the caller's content; the message names parameters only");
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_parameter_value_is_carried_to_the_run()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest
            {
                WorkflowName = Recoverable,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["tone"] = "formal" },
            });

        await WaitForStatusAsync(host, queued.RunId, RunStatus.Completed);

        probe.Tones.ShouldBe(["formal"]);
    }

    [Fact]
    public async Task A_malformed_session_id_is_refused_with_no_row_and_no_job()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest
                {
                    WorkflowName = Recoverable,
                    SessionId = new string('s', WorkflowSessionId.MaxLength + 1),
                }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_blank_workflow_name_and_an_empty_run_id_are_argument_errors()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;

        await Should.ThrowAsync<ArgumentException>(() => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = " " }));
        await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, RunId = Guid.Empty }));
        await Should.ThrowAsync<ArgumentNullException>(() => WithQueueAsync<WorkflowQueuedRun>(host, queue => queue.EnqueueRunAsync(null!).AsTask()));
    }

    /// <summary>Queuing turned off: the same refusal the HTTP preference gets (501), with no row and no job.</summary>
    [Fact]
    public async Task With_queuing_turned_off_the_call_is_refused_and_writes_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: static services => services.Configure<TraconAsyncRunOptions>(static options => options.Enabled = false));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.NotSupported);
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task While_the_process_drains_the_call_is_refused_and_writes_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: static services => services.Replace(ServiceDescriptor.Singleton<ITraconDrainState>(new FixedDrainState(isDraining: true))));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Draining);
        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    /// <summary>
    /// The queue refuses the job after the row is open: the row is closed Failed and the failure reaches the caller, so no
    /// run waits for a job that does not exist.
    /// </summary>
    [Fact]
    public async Task A_queue_that_refuses_the_job_closes_the_row_as_failed_and_the_caller_hears_of_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: static services => services.Replace(ServiceDescriptor.Singleton<IJobStore>(
                static _ => new RefusingJobStore(new InMemoryJobStore(), JobHandlerKeys.WorkflowRun))));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        await Should.ThrowAsync<InvalidOperationException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }));

        var row = (await WorkflowRunsOfAsync(host)).ShouldHaveSingleItem();

        row.Status.ShouldBe(RunStatus.Failed);
        (await JobsOfAsync(host)).ShouldBeEmpty();
    }

    /// <summary>
    /// A caller that goes away after the row is open must not leave a row with no job: the job is written on the token that
    /// cannot be cancelled.
    /// </summary>
    [Fact]
    public async Task The_job_is_written_on_a_token_that_cannot_be_cancelled()
    {
        var probe = new RecoveryProbe();
        var tokens = new List<CancellationToken>();

        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IJobStore>(
                _ => new TokenRecordingJobStore(new InMemoryJobStore(), tokens))));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        using var caller = new CancellationTokenSource();

        await WithQueueAsync(
            host,
            async queue => await queue.EnqueueRunAsync(new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }, caller.Token));

        tokens.ShouldHaveSingleItem().CanBeCanceled.ShouldBeFalse("the caller's token ends at the row; the job outlives it");
    }

    [Fact]
    public async Task A_call_that_was_cancelled_before_it_began_writes_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        // Whether the store notices the token is the store's; what the service promises is that a call it refused or
        // cancelled leaves no row without its job.
        try
        {
            await WithQueueAsync(
                host,
                async queue => await queue.EnqueueRunAsync(new WorkflowEnqueueRunRequest { WorkflowName = Recoverable }, caller.Token));
        }
        catch (OperationCanceledException)
        {
            // The call stopped before it wrote.
        }

        var rows = await WorkflowRunsOfAsync(host);
        var jobs = await JobsOfAsync(host);

        rows.Count.ShouldBe(jobs.Count, "a row never exists without its job");
    }

    /// <summary>The job store that records the token each enqueue was called with.</summary>
    /// <param name="inner">The store every call goes to.</param>
    /// <param name="tokens">Where the tokens are written.</param>
    private sealed class TokenRecordingJobStore(IJobStore inner, List<CancellationToken> tokens) : IJobStore
    {
        public ValueTask<JobRecord> EnqueueAsync(JobRecord job, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        {
            lock (tokens)
            {
                tokens.Add(cancellationToken);
            }

            return inner.EnqueueAsync(job, items, cancellationToken);
        }

        public ValueTask<JobRecord?> LeaseAsync(JobLeaseRequest request, CancellationToken cancellationToken = default)
            => inner.LeaseAsync(request, cancellationToken);

        public ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

        public ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
            => inner.MarkRunningAsync(lease, cancellationToken);

        public ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
            => inner.CompleteAsync(lease, completion, cancellationToken);

        public ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
            => inner.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);

        public ValueTask<bool> ReleaseInterruptedAsync(JobLease lease, CancellationToken cancellationToken = default)
            => inner.ReleaseInterruptedAsync(lease, cancellationToken);

        public ValueTask<bool> CancelAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => inner.CancelAsync(tenantId, jobId, cancellationToken);

        public ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
            => inner.GetAsync(tenantId, jobId, cancellationToken);

        public ValueTask<IReadOnlyList<JobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
            => inner.QueryAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
            => inner.ListItemsAsync(jobId, cancellationToken);

        public ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
            => inner.ReportItemAsync(item, cancellationToken);

        public ValueTask<IReadOnlyList<JobQueueDepth>> GetQueueDepthAsync(CancellationToken cancellationToken = default)
            => inner.GetQueueDepthAsync(cancellationToken);
    }
}
