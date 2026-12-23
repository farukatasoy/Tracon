using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// A cron firing of an eval schedule opens the eval run before its job and queues one item per case of the suite, as the
/// eval run endpoint does.
/// </summary>
/// <remarks>
/// The firing used to queue the job with the schedule's payload as its only item and opened no row: the handler found no
/// row and failed the job, and with a row the single item was no case, so no case ran. The worker here leases no lane the
/// job is queued in, so the queued job stays as the firing wrote it.
/// </remarks>
public sealed class JobWorkerScheduledEvalTests
{
    private const string Tenant = "tenant-a";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_cron_firing_of_an_eval_schedule_opens_its_run_before_its_job()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        var caseIds = await SuiteAsync(evals, Tenant, "suite", cases: 2);
        var schedule = await schedules.SaveAsync(Schedule(Tenant, "nightly", """{"suiteName":"suite"}""", clock, lane: "evals"), TestContext.Current.CancellationToken);
        using var host = Host(evals, new RecordingDefinitions());

        var job = await FireAsync(clock, jobs, schedules, host, Tenant);

        job.ScheduleId.ShouldBe(schedule.Id);
        job.Lane.ShouldBe("evals", "the schedule's own lane");
        job.ScheduledFor.ShouldBe(schedule.NextRunAt!.Value);
        (await jobs.ListItemsAsync(job.Id, TestContext.Current.CancellationToken)).Select(static item => item.Input)
            .ShouldBe(caseIds.Select(static id => id.ToString()), ignoreOrder: true);

        var run = (await evals.GetRunByJobIdAsync(Tenant, job.Id)).ShouldNotBeNull();

        run.Status.ShouldBe(EvalRunStatus.Pending);
        run.Total.ShouldBe(2);
        (await schedules.GetAsync(Tenant, "nightly")).ShouldNotBeNull().NextRunAt.ShouldNotBe(schedule.NextRunAt);
    }

    [Fact]
    public async Task A_cron_firing_reads_the_agent_version_in_the_schedules_tenant()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        var definitions = new RecordingDefinitions();
        _ = await SuiteAsync(evals, "tenant-b", "suite", cases: 1);
        await schedules.SaveAsync(Schedule("tenant-b", "nightly", """{"suiteName":"suite","agentVersion":3}""", clock), TestContext.Current.CancellationToken);
        using var host = Host(evals, definitions);

        var job = await FireAsync(clock, jobs, schedules, host, "tenant-b");

        definitions.TenantsSeen.ShouldBe(["tenant-b"], "the version lookup runs in the schedule's tenant");
        job.Payload.GetProperty("agentVersion").GetInt32().ShouldBe(3);
    }

    [Theory]
    [InlineData("""{"suiteName":"missing"}""", "suite 'missing' (SuiteNotFound)")]
    [InlineData("""{"suiteName":"empty"}""", "suite 'empty' (NoCases)")]
    [InlineData("""{"modelId":"x"}""", "(InvalidPayload)")]
    [InlineData("""["a"]""", "(InvalidPayload)")]
    [InlineData("""{"suiteName":"suite","numRepetitions":1.5}""", "(InvalidPayload)")]
    [InlineData("""{"suiteName":"suite","agentVersion":9}""", "suite 'suite' (VersionNotFound)")]
    [InlineData("""{"suiteName":"suite","modelId":"x"}""", "suite 'suite' (ModelNotSelectable)")]
    public async Task A_cron_firing_the_starter_refuses_writes_no_run_and_no_job_and_moves_on(string payload, string logged)
    {
        var log = new WorkerLogCollector();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        _ = await SuiteAsync(evals, Tenant, "suite", cases: 1);
        _ = await SuiteAsync(evals, Tenant, "empty", cases: 0);
        var refused = await schedules.SaveAsync(Schedule(Tenant, "refused", payload, clock), TestContext.Current.CancellationToken);
        await schedules.SaveAsync(Schedule(Tenant, "healthy", """{"suiteName":"suite"}""", clock), TestContext.Current.CancellationToken);
        using var host = Host(evals, new RecordingDefinitions(knownVersion: 3));

        // The due list comes in no particular order: the worker runs until the refused schedule has been dispatched too.
        var job = await FireAsync(clock, jobs, schedules, host, Tenant, log, until: () => log.Entries.Any(IsRefusal));

        job.ScheduleId.ShouldNotBe(refused.Id, "the healthy schedule fired");
        log.Entries.Where(IsRefusal).ShouldHaveSingleItem().Message.ShouldContain(logged, Case.Sensitive, "the refusal is logged with the suite and the reason");

        static bool IsRefusal((LogLevel Level, string Message, Exception? Exception) entry)
            => entry.Level == LogLevel.Warning && entry.Message.Contains("Eval schedule 'refused' did not start a run", StringComparison.Ordinal);
        (await jobs.QueryAsync(new JobQuery { TenantId = Tenant, ScheduleId = refused.Id }, TestContext.Current.CancellationToken)).ShouldBeEmpty();
        (await evals.QueryRunsAsync(new EvalRunQuery { TenantId = Tenant })).ShouldHaveSingleItem().JobId.ShouldBe(job.Id);
        (await schedules.GetAsync(Tenant, "refused")).ShouldNotBeNull().NextRunAt.ShouldNotBe(refused.NextRunAt, "the claim moved the schedule on");
    }

    [Fact]
    public async Task A_cron_firing_whose_enqueue_fails_closes_its_row_failed()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var evals = new InMemoryEvalStore();
        var inner = new InMemoryJobStore(clock);
        var jobs = FaultProxy<IJobStore>.Create(
            inner,
            new FaultPlan
            {
                Fail = static call => string.Equals(call.Method, nameof(IJobStore.EnqueueAsync), StringComparison.Ordinal) && call.Arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.Eval }
                    ? new InvalidOperationException("the queue is down")
                    : null,
            });
        var schedules = new InMemoryJobScheduleStore();
        _ = await SuiteAsync(evals, Tenant, "suite", cases: 2);
        await schedules.SaveAsync(Schedule(Tenant, "nightly", """{"suiteName":"suite"}""", clock), TestContext.Current.CancellationToken);

        // Another schedule due on the same tick: the failed row costs only its own tick.
        var other = await schedules.SaveAsync(
            Schedule(Tenant, "batch", """["x"]""", clock) with { HandlerKey = JobHandlerKeys.AgentBatch },
            TestContext.Current.CancellationToken);
        using var host = Host(evals, new RecordingDefinitions());

        var job = await FireAsync(clock, jobs, schedules, host, Tenant);

        job.ScheduleId.ShouldBe(other.Id);

        var run = (await evals.QueryRunsAsync(new EvalRunQuery { TenantId = Tenant })).ShouldHaveSingleItem();

        run.Status.ShouldBe(EvalRunStatus.Failed);
        run.Failed.ShouldBe(2);
    }

    private static async Task<JobRecord> FireAsync(
        ManualClock clock,
        IJobStore jobs,
        InMemoryJobScheduleStore schedules,
        TestJobHandlerHost host,
        string tenant,
        ILogger<JobWorkerBackgroundService>? logger = null,
        Func<bool>? until = null)
    {
        using var worker = new JobWorkerBackgroundService(
            jobs,
            schedules,
            host.Registry,
            host.Scopes,
            new StaticOptionsMonitor<TraconSchedulingOptions>(new TraconSchedulingOptions
            {
                MaxConcurrentJobs = 1,
                PollInterval = Poll,
                LeaseDuration = TimeSpan.FromMinutes(5),

                // No lane the firing queues in: the queued job stays as the firing wrote it.
                Lanes = ["no-such-lane"],
            }),
            new SchemaReadyGate([]),
            new NotDraining(),
            timeProvider: clock,
            logger: logger ?? NullLogger<JobWorkerBackgroundService>.Instance);

        await worker.StartAsync(TestContext.Current.CancellationToken);

        try
        {
            await WaitUntil.TrueAsync(() => clock.Pending.Contains(Poll), "the worker to arm its poll timer");
            clock.Advance(Poll);

            var found = await WaitUntil.ValueAsync(
                () => jobs.QueryAsync(new JobQuery { TenantId = tenant }, TestContext.Current.CancellationToken).AsTask(),
                static queued => queued.Count > 0,
                "the due schedule to queue its job");

            if (until is not null)
            {
                await WaitUntil.TrueAsync(until, "the rest of the tick");
            }

            return found.ShouldHaveSingleItem();
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    private static TestJobHandlerHost Host(InMemoryEvalStore evals, RecordingDefinitions definitions)
        => TestJobHandlerHost.With(services =>
        {
            services.AddSingleton<IEvalStore>(evals);
            services.AddSingleton<IAgentCatalog>(new StoredAgentCatalog());

            // The store holds versions of the suite's agent and no current definition, so none can take another model.
            services.AddSingleton(TestLookups.OverStore(
                definitions, new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider()), TestData.Registry())));
        });

    private static async Task<IReadOnlyList<Guid>> SuiteAsync(InMemoryEvalStore evals, string tenant, string name, int cases)
    {
        var suite = await evals.SaveSuiteAsync(new EvalSuite
        {
            TenantId = tenant,
            Name = name,
            AgentName = "agent",
            Checks = JsonDocument.Parse("""[{"kind":"nonEmpty"}]""").RootElement.Clone(),
        });

        var saved = await evals.ReplaceCasesAsync(
            suite.Id,
            [.. Enumerable.Range(0, cases).Select(index => new EvalCase { SuiteId = suite.Id, Seq = index, Query = $"question {index}" })]);

        return [.. saved.Select(static evalCase => evalCase.Id)];
    }

    private static JobSchedule Schedule(string tenant, string name, string payload, ManualClock clock, string lane = JobLanes.Default)
    {
        var now = clock.GetUtcNow();

        return new JobSchedule
        {
            TenantId = tenant,
            Name = name,
            HandlerKey = JobHandlerKeys.Eval,
            TargetName = "agent",
            Lane = lane,
            Cron = "*/5 * * * *",
            Enabled = true,
            Payload = JsonDocument.Parse(payload).RootElement.Clone(),
            NextRunAt = now.AddMinutes(-1),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private sealed class NotDraining : ITraconDrainState
    {
        public bool IsDraining => false;
    }

    /// <summary>Lists the suite's agent as a stored one, so a version may be asked for.</summary>
    private sealed class StoredAgentCatalog : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor { Name = "agent", Origin = AgentDefinitionOrigin.Database, SourceName = "database", Version = 3 },
            ]);

        public ValueTask<Microsoft.Agents.AI.AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The firing does not resolve the agent.");
    }

    /// <summary>Knows one version of the agent and records the ambient tenant of every version lookup.</summary>
    private sealed class RecordingDefinitions(int knownVersion = 3) : IAgentDefinitionStore
    {
        public List<string?> TenantsSeen { get; } = [];

        public ValueTask<AgentDefinition?> GetVersionAsync(string name, int version, CancellationToken cancellationToken = default)
        {
            TenantsSeen.Add(AmbientTenantScope.Current);

            return new(version == knownVersion ? TestData.Definition(name) with { Version = version } : null);
        }

        public ValueTask<AgentDefinition?> GetAsync(string name, CancellationToken cancellationToken = default) => new((AgentDefinition?)null);

        public ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AgentDefinition> SaveAsync(AgentDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AgentDefinition> RollbackAsync(string name, int version, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
