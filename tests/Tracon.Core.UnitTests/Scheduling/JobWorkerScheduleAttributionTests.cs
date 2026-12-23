using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Tests.Common;

namespace Tracon.Core.UnitTests.Scheduling;

/// <summary>
/// A cron firing queues its job as the user the schedule records, over any user its payload names, and never fires a
/// schedule for a key that carries one run.
/// </summary>
/// <remarks>
/// The firing used to copy the payload as written, so the user an administrator typed into it was the user the runs were
/// recorded, charged and authorized as. A row for a single-run key, saved before the endpoint refused those keys or written
/// by code, replayed its one run again on every firing. The worker here leases no lane the job is queued in, so the queued
/// job stays as the firing wrote it.
/// </remarks>
public sealed class JobWorkerScheduleAttributionTests
{
    private const string Tenant = "tenant-a";
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_batch_firing_writes_the_schedules_user_over_the_one_its_payload_names()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        await schedules.SaveAsync(
            Schedule(JobHandlerKeys.AgentBatch, """{"items":["hello"],"userId":"bob","labels":{"team":"payments"}}""", clock) with { UserId = "ada" },
            TestContext.Current.CancellationToken);

        var job = await FireAsync(clock, jobs, schedules, Host());

        var content = JobPayload.Read(JobHandlerKeys.AgentBatch, job.Payload);

        content.UserId.ShouldBe("ada", "the schedule's user, not the one the payload names");
        content.Labels.ShouldNotBeNull()["team"].ShouldBe("payments", "the labels travel as written");
        (await jobs.ListItemsAsync(job.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem().Input.ShouldBe("hello");
    }

    [Fact]
    public async Task A_firing_of_a_schedule_with_no_user_queues_a_job_with_no_user()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        await schedules.SaveAsync(Schedule(JobHandlerKeys.Workflow, """{"items":["hello"],"userId":"bob"}""", clock), TestContext.Current.CancellationToken);

        var job = await FireAsync(clock, jobs, schedules, Host());

        JobPayload.Read(JobHandlerKeys.Workflow, job.Payload).UserId.ShouldBeNull("an upgraded row has no user until someone saves it again");
    }

    [Fact]
    public async Task An_eval_firing_writes_the_schedules_user_over_the_one_its_payload_names()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var evals = new InMemoryEvalStore();
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        await SuiteAsync(evals);
        await schedules.SaveAsync(
            Schedule(JobHandlerKeys.Eval, """{"suiteName":"suite","userId":"bob","labels":{"team":"payments"}}""", clock) with { UserId = "ada" },
            TestContext.Current.CancellationToken);

        var job = await FireAsync(clock, jobs, schedules, Host(evals));

        var payload = EvalJobPayload.TryRead(job.Payload).ShouldNotBeNull();

        payload.UserId.ShouldBe("ada");
        payload.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    [Theory]
    [InlineData(JobHandlerKeys.AgentRun)]
    [InlineData(JobHandlerKeys.ApprovalResume)]
    [InlineData(JobHandlerKeys.RunContinuation)]
    [InlineData(JobHandlerKeys.WorkflowRun)]
    public async Task A_row_for_a_key_that_carries_one_run_is_claimed_logged_and_never_queued(string handlerKey)
    {
        var log = new WorkerLogCollector();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var jobs = new InMemoryJobStore(clock);
        var schedules = new InMemoryJobScheduleStore();
        var stale = await schedules.SaveAsync(
            Schedule(handlerKey, """{"runId":"00000000-0000-0000-0000-000000000001"}""", clock) with { Name = "stale", UserId = "bob" },
            TestContext.Current.CancellationToken);

        // A healthy schedule due on the same tick proves the tick ran past the refused row.
        await schedules.SaveAsync(Schedule(JobHandlerKeys.AgentBatch, """["x"]""", clock), TestContext.Current.CancellationToken);

        var job = await FireAsync(clock, jobs, schedules, Host(), log, until: () => log.Entries.Any(IsRefusal));

        job.ScheduleId.ShouldNotBe(stale.Id);
        (await jobs.QueryAsync(new JobQuery { TenantId = Tenant, ScheduleId = stale.Id }, TestContext.Current.CancellationToken)).ShouldBeEmpty();

        var advanced = (await schedules.GetAsync(Tenant, "stale")).ShouldNotBeNull();

        advanced.NextRunAt.ShouldNotBeNull().ShouldBeGreaterThan(clock.GetUtcNow(), "the claim moved the row on, so it is not due on the next tick");
        log.Entries.Where(IsRefusal).ShouldHaveSingleItem().Message.ShouldContain("Delete the schedule");

        static bool IsRefusal((LogLevel Level, string Message, Exception? Exception) entry)
            => entry.Level == LogLevel.Warning && entry.Message.Contains("Schedule 'stale' names the handler key", StringComparison.Ordinal);
    }

    private static async Task<JobRecord> FireAsync(
        ManualClock clock,
        InMemoryJobStore jobs,
        InMemoryJobScheduleStore schedules,
        TestJobHandlerHost host,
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
                () => jobs.QueryAsync(new JobQuery { TenantId = Tenant }, TestContext.Current.CancellationToken).AsTask(),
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

    private static TestJobHandlerHost Host(InMemoryEvalStore? evals = null)
        => TestJobHandlerHost.With(services =>
        {
            services.AddSingleton<IEvalStore>(evals ?? new InMemoryEvalStore());
            services.AddSingleton<IAgentCatalog>(new EmptyCatalog());
            services.AddSingleton<IAgentDefinitionStore>(new NoDefinitions());
            services.AddSingleton(new AgentDefinitionLookup([]));
        });

    private static async Task SuiteAsync(InMemoryEvalStore evals)
    {
        var suite = await evals.SaveSuiteAsync(new EvalSuite
        {
            TenantId = Tenant,
            Name = "suite",
            AgentName = "agent",
            Checks = JsonDocument.Parse("""[{"kind":"nonEmpty"}]""").RootElement.Clone(),
        });

        await evals.ReplaceCasesAsync(suite.Id, [new EvalCase { SuiteId = suite.Id, Seq = 0, Query = "question" }]);
    }

    private static JobSchedule Schedule(string handlerKey, string payload, ManualClock clock)
    {
        var now = clock.GetUtcNow();

        return new JobSchedule
        {
            TenantId = Tenant,
            Name = "nightly",
            HandlerKey = handlerKey,
            TargetName = "agent",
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

    private sealed class EmptyCatalog : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)[]);

        public ValueTask<Microsoft.Agents.AI.AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The firing does not resolve the agent.");
    }

    private sealed class NoDefinitions : IAgentDefinitionStore
    {
        public ValueTask<AgentDefinition?> GetVersionAsync(string name, int version, CancellationToken cancellationToken = default)
            => new((AgentDefinition?)null);

        public ValueTask<AgentDefinition?> GetAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AgentDefinition> SaveAsync(AgentDefinition definition, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<AgentDefinition> RollbackAsync(string name, int version, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
