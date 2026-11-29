using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using static Tracon.Core.UnitTests.Scheduling.JobAttemptProbes;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// One <c>tracon.job</c> span per attempt of a job, written by the real worker and read by a listener on every Tracon source:
/// its tags, its outcome for each way an attempt ends, its place in the trace, and that it carries no exception message.
/// </summary>
/// <remarks>
/// <para>
/// A listener is process-wide and the test classes run side by side, so every assertion reads the spans of its own job by the
/// job-id tag and never counts the spans the listener saw.
/// </para>
/// <para>
/// The run spans of a queued run, and the trace the run recorder stores for them, are read in the functional tests
/// (<c>QueuedRunJobSpanTests</c>): this class has no run to start.
/// </para>
/// </remarks>
public sealed class JobWorkerActivityTests
{
    private const string SecretMessage = "Order 42 of Jane Doe failed with key sk-live-0123456789.";

    [Fact]
    public async Task A_completed_attempt_has_one_root_consumer_span_with_the_job_tags_and_no_error()
    {
        using var spans = new JobSpans();
        var handler = new CallbackHandler(static _ => ValueTask.CompletedTask);
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "completes");

            var span = await spans.EndedAsync(id, attempt: 1);

            span.Kind.ShouldBe(ActivityKind.Consumer);
            span.OperationName.ShouldBe(TraconDiagnostics.JobActivityName);
            span.Source.Name.ShouldBe(TraconDiagnostics.ActivitySourceName);
            span.ParentSpanId.ToString().ShouldBe(default(ActivitySpanId).ToString(), "a job span starts its own trace");
            span.GetTagItem(TraconDiagnostics.Tags.JobId).ShouldBe(id.ToString());
            span.GetTagItem(TraconDiagnostics.Tags.JobHandlerKey).ShouldBe(JobHandlerKeys.AgentBatch);
            span.GetTagItem(TraconDiagnostics.Tags.Lane).ShouldBe(JobLanes.Default);
            span.GetTagItem(TraconDiagnostics.Tags.TenantId).ShouldBe(Tenant);
            span.GetTagItem(TraconDiagnostics.Tags.JobAttempt).ShouldBe(1);
            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("completed");
            span.Status.ShouldBe(ActivityStatusCode.Unset);
            span.Events.ShouldBeEmpty();

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task The_handler_runs_inside_the_job_span_so_what_it_starts_is_the_spans_child()
    {
        // 🚨 The span is opened in the worker's own body. One opened in an async helper is gone by the time the handler runs:
        // Activity.Current is written inside the helper's own flow and does not come back, and every run the handler starts
        // would begin a trace of its own.
        using var spans = new JobSpans();
        using var source = new ActivitySource(JobSpans.TestSourceName);
        string? seenInHandler = null;
        var handler = new CallbackHandler(
            _ =>
            {
                seenInHandler = Activity.Current?.OperationName;

                // What a run does at its start: a span under whatever is current.
                using var child = source.StartActivity("child-of-the-handler", ActivityKind.Internal);

                return ValueTask.CompletedTask;
            });
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "nests");

            var job = await spans.EndedAsync(id, attempt: 1);
            var child = await spans.EndedChildAsync("child-of-the-handler", job);

            seenInHandler.ShouldBe(TraconDiagnostics.JobActivityName);
            child.TraceId.ShouldBe(job.TraceId);
            child.ParentSpanId.ShouldBe(job.SpanId);

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_job_span_does_not_join_the_trace_the_worker_was_started_under()
    {
        using var spans = new JobSpans();
        using var source = new ActivitySource(JobSpans.TestSourceName);
        var handler = new CallbackHandler(static _ => ValueTask.CompletedTask);
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            // The worker's loop inherits the ambient span of whoever starts the host. The job was not that caller's work.
            using var ambient = source.StartActivity("host-start", ActivityKind.Internal).ShouldNotBeNull();

            var id = await EnqueueAndStartAsync(worker, store, "ambient");

            var span = await spans.EndedAsync(id, attempt: 1);

            span.TraceId.ShouldNotBe(ambient.TraceId);
            span.ParentSpanId.ToString().ShouldBe(default(ActivitySpanId).ToString());

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_failed_last_attempt_ends_in_error_with_the_exception_type_and_never_its_message()
    {
        using var spans = new JobSpans();
        var handler = new CallbackHandler(static _ => throw new InvalidOperationException(SecretMessage));
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "fails", maxAttempts: 1);

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.StatusDescription.ShouldBe(typeof(InvalidOperationException).FullName);

            var exceptionEvent = span.Events.ShouldHaveSingleItem();

            exceptionEvent.Name.ShouldBe("exception");
            exceptionEvent.Tags.ShouldHaveSingleItem().ShouldBe(KeyValuePair.Create<string, object?>("exception.type", typeof(InvalidOperationException).FullName));

            // The span is a sink the host exports: nothing the exception said may be on it, in any field.
            JobSpans.Everything(span).ShouldNotContain(text => text.Contains("Jane", StringComparison.Ordinal) || text.Contains("sk-live", StringComparison.Ordinal));

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_failed_attempt_with_attempts_left_ends_as_retry_and_the_next_attempt_has_a_span_and_trace_of_its_own()
    {
        using var spans = new JobSpans();
        var calls = 0;
        var handler = new CallbackHandler(
            _ => Interlocked.Increment(ref calls) == 1
                ? throw new InvalidOperationException(SecretMessage)
                : ValueTask.CompletedTask);
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "retries", maxAttempts: 3);

            var first = await spans.EndedAsync(id, attempt: 1);
            var second = await spans.EndedAsync(id, attempt: 2);

            first.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("retry");
            first.Status.ShouldBe(ActivityStatusCode.Error);
            second.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("completed");
            second.Status.ShouldBe(ActivityStatusCode.Unset);
            second.TraceId.ShouldNotBe(first.TraceId, "each attempt is its own trace root");

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_handler_that_fails_for_good_ends_the_span_with_its_code_and_not_its_reason()
    {
        using var spans = new JobSpans();
        var handler = new CallbackHandler(static _ => throw new JobPermanentFailureException("order.not-found", SecretMessage, new KeyNotFoundException(SecretMessage)));
        var store = new InMemoryJobStore();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "permanent", maxAttempts: 3);

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.StatusDescription.ShouldBe("order.not-found");
            JobSpans.Everything(span).ShouldNotContain(text => text.Contains("Jane", StringComparison.Ordinal) || text.Contains("sk-live", StringComparison.Ordinal));

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task An_attempt_that_reaches_its_time_limit_ends_as_time_limit_with_the_limits_code()
    {
        // The limit is armed on the worker's clock, so the test moves that clock to it: nothing waits for real time.
        var limit = TimeSpan.FromSeconds(30);
        var clock = new ManualClock();
        using var spans = new JobSpans();
        var store = new ProbeJobStore(new InMemoryJobStore());
        var handler = new TokenProbeHandler();
        var (worker, host) = Worker(store, handler, clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAsync(store, "slow", maxAttempts: 1, maxDuration: limit);

            await StartOnClockAsync(worker, clock);
            await handler.For("slow").Started.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

            clock.Pending.ShouldContain(limit);
            clock.Advance(limit);

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("time_limit");
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.StatusDescription.ShouldBe(JobErrorCodes.MaxDurationExceeded);

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task An_attempt_whose_result_the_store_never_takes_ends_as_unwritten_and_not_as_a_span_with_no_outcome()
    {
        // The handler finishes while the worker stops, and the store does not answer the completion: the worker writes nothing
        // for the attempt and the job is left to its lease. No branch of the worker names an outcome for that, and the span of
        // the attempt still says so.
        using var spans = new JobSpans();
        var store = new ProbeJobStore(new InMemoryJobStore())
        {
            BeforeComplete = static _ => Task.FromException(new TimeoutException("The store did not answer in time.")),
        };
        var handler = new TokenProbeHandler { DefaultBehavior = ProbeBehavior.ReturnOnToken };
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAsync(store, "unwritten", maxAttempts: 1);

            await worker.StartAsync(TestContext.Current.CancellationToken);
            await handler.For("unwritten").Started.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
            await worker.StopAsync(TestContext.Current.CancellationToken);

            var span = await spans.EndedAsync(id, attempt: 1);

            store.CompleteCalls.ShouldBeGreaterThan(0, "the worker tried to write the completion");
            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("unwritten");
            span.Status.ShouldBe(ActivityStatusCode.Unset, "the job is not failed: it is left to its lease");
        }
    }

    [Fact]
    public async Task A_job_whose_attempt_limit_is_used_up_fails_without_running_and_its_span_names_the_code()
    {
        var clock = ManualClock.WithSystemTimers(systemTimestamp: false);
        using var spans = new JobSpans();
        var store = new InMemoryJobStore(clock);
        var handler = new CallbackHandler(static _ => ValueTask.CompletedTask);
        var (worker, host) = Worker(store, handler, clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAtAsync(store, clock, maxAttempts: 1);

            // A worker that died leased the job (attempt 1) and never renewed it.
            (await store.LeaseAsync(new JobLeaseRequest { Owner = "dead-worker", LeaseDuration = TimeSpan.FromMinutes(1) }, TestContext.Current.CancellationToken))
                .ShouldNotBeNull();
            clock.Advance(TimeSpan.FromMinutes(2));

            await worker.StartAsync(TestContext.Current.CancellationToken);

            var span = await spans.EndedAsync(id, attempt: 2);

            handler.Calls.ShouldBe(0, "a job limited to one attempt did not run a second time");
            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.StatusDescription.ShouldBe(JobErrorCodes.AttemptsExhausted);

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_host_scope_that_cannot_be_opened_fails_the_job_before_the_handler_and_its_span_names_the_code()
    {
        using var spans = new JobSpans();
        var store = new InMemoryJobStore();
        var handler = new CallbackHandler(static _ => ValueTask.CompletedTask);
        using var host = TestJobHandlerHost.For((JobHandlerKeys.AgentBatch, handler));
        using var worker = WorkerWith(store, host, new JobTenantBindings(CapSource: null, new RefusingHostScope()));

        var id = await EnqueueAndStartAsync(worker, store, "scope", maxAttempts: 1);
        var span = await spans.EndedAsync(id, attempt: 1);

        handler.Calls.ShouldBe(0);
        span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
        span.Status.ShouldBe(ActivityStatusCode.Error);
        span.StatusDescription.ShouldBe(JobErrorCodes.HostTenantScopeFailed);
        JobSpans.Everything(span).ShouldNotContain(static text => text.Contains("the tenant is unknown to the host", StringComparison.Ordinal));

        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_handler_the_container_cannot_build_fails_the_job_and_its_span_names_the_code()
    {
        using var spans = new JobSpans();
        var store = new InMemoryJobStore();
        using var host = TestJobHandlerHost.With(static _ => { }, (JobHandlerKeys.AgentBatch, typeof(HandlerWithAMissingDependency)));
        using var worker = WorkerWith(store, host, tenancy: null);

        var id = await EnqueueAndStartAsync(worker, store, "unbuildable", maxAttempts: 3);
        var span = await spans.EndedAsync(id, attempt: 1);

        span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
        span.Status.ShouldBe(ActivityStatusCode.Error);
        span.StatusDescription.ShouldBe(JobErrorCodes.HandlerActivationFailed, "a missing dependency is a mistake of the host, and another attempt cannot fix it");

        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_cancelled_job_ends_as_cancelled_and_is_not_an_error()
    {
        using var spans = new JobSpans();
        var store = new InMemoryJobStore();
        var handler = new TokenProbeHandler();
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "slow");

            await handler.For("slow").Started.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
            (await store.CancelAsync(Tenant, id, TestContext.Current.CancellationToken)).ShouldBeTrue();

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("cancelled");
            span.Status.ShouldBe(ActivityStatusCode.Unset, "a cancel is the caller's choice, not a failure of the attempt");

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_job_whose_lease_another_worker_took_ends_as_lease_lost_and_writes_nothing_else()
    {
        using var spans = new JobSpans();
        var clock = new ManualClock();
        var store = new ProbeJobStore(new InMemoryJobStore()) { RefuseRenewals = true };
        var handler = new TokenProbeHandler();
        var (worker, host) = Worker(store, handler, clock: clock);

        using (host)
        using (worker)
        {
            var id = await EnqueueAsync(store, "slow");

            await StartOnClockAsync(worker, clock);
            await handler.For("slow").Started.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

            // The lease runs for five minutes and is renewed at a third of that: the first renewal is refused.
            await WaitUntil.TrueAsync(() => clock.Pending.Contains(TimeSpan.FromSeconds(100)), "the renewal timer to be armed");
            clock.Advance(TimeSpan.FromSeconds(100));

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("lease_lost");
            span.Status.ShouldBe(ActivityStatusCode.Unset);

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task An_attempt_the_handler_gives_back_while_the_worker_stops_ends_as_interrupted()
    {
        using var spans = new JobSpans();
        var store = new InMemoryJobStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CallbackHandler(
            async token =>
            {
                started.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); // delay: simulated
                }
                catch (OperationCanceledException)
                {
                    throw new JobInterruptedException("The host stopped before the first call out.");
                }
            });
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = await EnqueueAndStartAsync(worker, store, "interrupted");

            await started.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
            await worker.StopAsync(TestContext.Current.CancellationToken);

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("interrupted");
            span.Status.ShouldBe(ActivityStatusCode.Unset);
        }
    }

    [Fact]
    public async Task A_job_no_handler_is_registered_for_fails_without_running_and_its_span_names_a_constant_not_the_key()
    {
        using var spans = new JobSpans();
        var store = new InMemoryJobStore();
        var handler = new CallbackHandler(static _ => ValueTask.CompletedTask);
        var (worker, host) = Worker(store, handler);

        using (host)
        using (worker)
        {
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            await store.EnqueueAsync(
                new JobRecord
                {
                    Id = id,
                    TenantId = Tenant,
                    HandlerKey = "unregistered.key.from.a.row",
                    TargetName = "orphan",
                    Status = JobStatus.Pending,
                    MaxAttempts = 1,
                    ScheduledFor = now,
                    CreatedAt = now,
                },
                [],
                TestContext.Current.CancellationToken);

            await worker.StartAsync(TestContext.Current.CancellationToken);

            var span = await spans.EndedAsync(id, attempt: 1);

            span.GetTagItem(TraconDiagnostics.Tags.JobHandlerKey).ShouldBe(JobWorkerBackgroundService.UnregisteredHandlerKeyTag);
            span.GetTagItem(TraconDiagnostics.Tags.JobOutcome).ShouldBe("failed");
            span.Status.ShouldBe(ActivityStatusCode.Error);
            span.StatusDescription.ShouldBe(JobErrorCodes.UnknownHandlerKey);
            JobSpans.Everything(span).ShouldNotContain(text => text.Contains("unregistered.key", StringComparison.Ordinal));
            handler.Calls.ShouldBe(0);

            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Queues one job at the moment <paramref name="clock"/> shows, so a worker that follows that clock may lease it.</summary>
    private static async Task<Guid> EnqueueAtAsync(InMemoryJobStore store, TimeProvider clock, int maxAttempts)
    {
        var id = Guid.NewGuid();
        var now = clock.GetUtcNow();

        await store.EnqueueAsync(
            new JobRecord
            {
                Id = id,
                TenantId = Tenant,
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = "limit",
                Status = JobStatus.Pending,
                MaxAttempts = maxAttempts,
                ScheduledFor = now,
                CreatedAt = now,
            },
            [],
            TestContext.Current.CancellationToken);

        return id;
    }

    /// <summary>A worker over a host the test built, with the host's tenant bindings.</summary>
    private static JobWorkerBackgroundService WorkerWith(InMemoryJobStore store, TestJobHandlerHost host, JobTenantBindings? tenancy)
        => new(
            store,
            new InMemoryJobScheduleStore(),
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions { MaxConcurrentJobs = 4, PollInterval = Poll }),
            new SchemaReadyGate([]),
            new StaticDrainState(),
            logger: NullLogger<JobWorkerBackgroundService>.Instance,
            tenancy: tenancy);

    /// <summary>A host scope that refuses to open, the way a tenant lookup that fails does.</summary>
    private sealed class RefusingHostScope : IHostTenantScope
    {
        public IDisposable? Begin(string tenantId) => throw new InvalidOperationException("the tenant is unknown to the host");
    }

    /// <summary>A handler whose constructor asks for a service nobody registered.</summary>
    private sealed class HandlerWithAMissingDependency(MissingDependency dependency) : IJobHandler
    {
        public ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            _ = dependency;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class MissingDependency;

    private sealed class StaticDrainState : ITraconDrainState
    {
        public bool IsDraining => false;
    }

    /// <summary>Queues one job and starts the worker, which leases it at its first poll.</summary>
    private static async Task<Guid> EnqueueAndStartAsync(
        JobWorkerBackgroundService worker,
        IJobStore store,
        string target,
        int? maxAttempts = 1,
        TimeSpan? maxDuration = null)
    {
        var id = await EnqueueAsync(store, target, maxAttempts, maxDuration);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        return id;
    }

    /// <summary>Runs <paramref name="body"/> for each job and counts the calls.</summary>
    private sealed class CallbackHandler(Func<CancellationToken, ValueTask> body) : IJobHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async ValueTask ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);

            await body(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A listener on every Tracon source that keeps the spans which ended.</summary>
    private sealed class JobSpans : IDisposable
    {
        public const string TestSourceName = "Tracon.Tests.JobSpans";

        private readonly ConcurrentQueue<Activity> _ended = new();
        private readonly ActivityListener _listener;

        public JobSpans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name.StartsWith("Tracon", StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _ended.Enqueue,
            };

            ActivitySource.AddActivityListener(_listener);
        }

        /// <summary>Waits for the span of attempt <paramref name="attempt"/> of job <paramref name="jobId"/> to end.</summary>
        public Task<Activity> EndedAsync(Guid jobId, int attempt)
            => WaitUntil.ValueAsync(
                () => Task.FromResult(_ended.FirstOrDefault(span =>
                    string.Equals(span.OperationName, TraconDiagnostics.JobActivityName, StringComparison.Ordinal)
                    && string.Equals(span.GetTagItem(TraconDiagnostics.Tags.JobId) as string, jobId.ToString(), StringComparison.Ordinal)
                    && span.GetTagItem(TraconDiagnostics.Tags.JobAttempt) is int tagged && tagged == attempt)),
                static span => span is not null,
                $"the span of attempt {attempt} of job {jobId} to end")!;

        /// <summary>Waits for the span named <paramref name="name"/> that ended under <paramref name="parent"/>.</summary>
        public Task<Activity> EndedChildAsync(string name, Activity parent)
            => WaitUntil.ValueAsync(
                () => Task.FromResult(_ended.FirstOrDefault(span => string.Equals(span.OperationName, name, StringComparison.Ordinal) && span.TraceId == parent.TraceId)),
                static span => span is not null,
                $"the span {name} to end")!;

        /// <summary>Every piece of text the span carries: tag values, status description and event tags.</summary>
        public static IEnumerable<string> Everything(Activity span)
        {
            foreach (var tag in span.TagObjects)
            {
                yield return Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }

            yield return span.StatusDescription ?? string.Empty;
            yield return span.DisplayName;

            foreach (var spanEvent in span.Events)
            {
                yield return spanEvent.Name;

                foreach (var tag in spanEvent.Tags)
                {
                    yield return Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
                }
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
