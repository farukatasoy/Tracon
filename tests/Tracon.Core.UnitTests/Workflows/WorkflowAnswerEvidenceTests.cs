namespace Tracon.Core.UnitTests.Workflows;

/// <summary>
/// The rule that says a tool approval was never used: it holds only on a job that is there and that no worker ever leased.
/// </summary>
public sealed class WorkflowAnswerEvidenceTests
{
    private const string Tenant = "default";

    private readonly InMemoryRunStore _runs = new();
    private readonly InMemoryJobStore _jobs = new();

    [Fact]
    public async Task A_job_that_still_waits_proves_nothing()
    {
        // A worker can take it between this read and whatever is done with the answer.
        var answer = await QueuedAsync();

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_a_worker_holds_proves_nothing(bool running)
    {
        var answer = await QueuedAsync();
        var leased = await LeaseAsync();

        if (running)
        {
            var lease = new JobLease { JobId = leased.Id, Owner = leased.LeaseOwner!, Attempt = leased.Attempt };
            (await _jobs.MarkRunningAsync(lease, TestContext.Current.CancellationToken)).ShouldBeTrue();
        }

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_job_cancelled_before_a_worker_took_it_is_unused()
    {
        var answer = await QueuedAsync();
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await ProvesAsync(answer)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_job_cancelled_after_a_worker_took_it_proves_nothing()
    {
        var answer = await QueuedAsync();
        await LeaseAsync();
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_job_a_stopping_host_gave_back_proves_nothing_although_its_attempt_is_zero_again()
    {
        var answer = await QueuedAsync();
        var leased = await LeaseAsync();
        var lease = new JobLease { JobId = leased.Id, Owner = leased.LeaseOwner!, Attempt = leased.Attempt };
        (await _jobs.ReleaseInterruptedAsync(lease, TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await _jobs.GetAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken))!.Attempt.ShouldBe(0);

        (await ProvesAsync(answer)).ShouldBeFalse();
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await ProvesAsync(answer)).ShouldBeFalse("ended, and still a worker took it");
    }

    [Fact]
    public async Task An_answer_with_no_job_proves_nothing()
    {
        // A streamed answer never has one, and a job that was removed or never written looks the same.
        var answer = Answer(Guid.NewGuid());
        await OpenRunAsync(answer.ResponseRunId);

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(WorkflowResponseStatus.Delivered)]
    [InlineData(WorkflowResponseStatus.Abandoned)]
    public async Task A_record_that_is_no_longer_accepted_proves_nothing(WorkflowResponseStatus status)
    {
        var answer = await QueuedAsync();
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await ProvesAsync(answer with { Status = status })).ShouldBeFalse();
    }

    [Fact]
    public async Task A_run_that_was_removed_proves_nothing_although_its_job_is_there()
    {
        var answer = Answer(Guid.NewGuid());
        await EnqueueAsync(answer.ResponseRunId);
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_run_that_another_run_continues_proves_nothing()
    {
        var answer = await QueuedAsync();
        (await _jobs.CancelAsync(Tenant, answer.ResponseRunId, TestContext.Current.CancellationToken)).ShouldBeTrue();
        await OpenRunAsync(Guid.NewGuid(), continues: answer.ResponseRunId);

        (await ProvesAsync(answer)).ShouldBeFalse();
    }

    private static WorkflowResponseRecord Answer(Guid runId) => new()
    {
        ResponseRunId = runId,
        SourceRunId = Guid.NewGuid(),
        SessionId = "session",
        RequestId = "request",
        AnswerHash = "hash",
        ClaimScope = "session",
        Status = WorkflowResponseStatus.Accepted,
        RespondedAt = DateTimeOffset.UtcNow,
        TenantId = Tenant,
    };

    private async Task<WorkflowResponseRecord> QueuedAsync()
    {
        var answer = Answer(Guid.NewGuid());
        await OpenRunAsync(answer.ResponseRunId);
        await EnqueueAsync(answer.ResponseRunId);

        return answer;
    }

    private async Task OpenRunAsync(Guid runId, Guid? continues = null)
        => await _runs.StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = "approval",
                Kind = RunKind.Workflow,
                WorkflowName = "approval",
                Status = RunStatus.Queued,
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = Tenant,
                SessionId = "session",
                ContinuedFromRunId = continues,
            },
            TestContext.Current.CancellationToken);

    private async Task EnqueueAsync(Guid runId)
        => await _jobs.EnqueueAsync(
            new JobRecord
            {
                Id = runId,
                TenantId = Tenant,
                HandlerKey = JobHandlerKeys.WorkflowRun,
                TargetName = "approval",
                Status = JobStatus.Pending,
                ScheduledFor = DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedAt = DateTimeOffset.UtcNow,
            },
            [],
            TestContext.Current.CancellationToken);

    private async Task<JobRecord> LeaseAsync()
        => (await _jobs.LeaseAsync(
            new JobLeaseRequest { Owner = "worker", LeaseDuration = TimeSpan.FromMinutes(1) },
            TestContext.Current.CancellationToken)).ShouldNotBeNull();

    private ValueTask<bool> ProvesAsync(WorkflowResponseRecord answer)
        => WorkflowAnswerEvidence.ProvesToolApprovalUnusedAsync(_runs, _jobs, answer, Tenant, TestContext.Current.CancellationToken);
}
