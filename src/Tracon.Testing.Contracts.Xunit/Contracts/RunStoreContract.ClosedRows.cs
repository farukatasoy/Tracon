using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

// The scenarios for a row that is closed: which writes leave it as it is, which open it again, and the one cancelled row a
// start or a close may still write (a row its job continues).
public abstract partial class RunStoreContract
{
    [Fact]
    public async Task StartRunAsync_leaves_a_canceled_row_as_it_is_and_returns_it()
    {
        // A queued run whose job is cancelled after a worker took it and before the worker opened the row: the cancel closed
        // the row, and the worker's start must not write it back to running. The caller learns it from the row it gets.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var canceledAt = DateTimeOffset.UtcNow;
        await Store.StartRunAsync(TestData.Run(runId) with { Status = RunStatus.Queued, UserId = "ada" });
        (await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Canceled, CompletedAt = canceledAt })).ShouldBeTrue();

        var returned = await Store.StartRunAsync(TestData.Run(runId, "the-worker") with { Status = RunStatus.Running });

        returned.Status.ShouldBe(RunStatus.Canceled, "the start returns the row as it is");

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Canceled);
        row.CompletedAt.ShouldNotBeNull();
        row.AgentName.ShouldNotBe("the-worker", StringComparer.Ordinal);
        row.UserId.ShouldBe("ada");
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Failed)]
    public async Task StartRunAsync_opens_a_completed_or_failed_row_again(RunStatus closedAs)
    {
        // A retry runs under the same id: the next attempt of a job opens the row its failed attempt closed.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = closedAs,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = closedAs == RunStatus.Failed
                ? new RunError { Type = "UpstreamError", Message = "Provider timed out.", Class = RunErrorClass.ProviderError, Fingerprint = "fp-1" }
                : null,
        });

        (await Store.StartRunAsync(TestData.Run(runId))).Status.ShouldBe(RunStatus.Running);
        var reopened = (await Store.GetRunAsync(runId)).ShouldNotBeNull();
        reopened.Status.ShouldBe(RunStatus.Running);
        reopened.CompletedAt.ShouldBeNull();
        reopened.Error.ShouldBeNull();
    }

    [Fact]
    public async Task StartRunAsync_opens_a_canceled_row_its_job_continues()
    {
        // The worker that ran the row stopped or lost its lease, and nobody asked for the stop: the row says so with the
        // interrupted error type and no cancel request, and the job's next attempt opens it under the same id.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(Interrupted(runId));

        (await Store.StartRunAsync(TestData.Run(runId))).Status.ShouldBe(RunStatus.Running);
        var reopened = (await Store.GetRunAsync(runId)).ShouldNotBeNull();
        reopened.Status.ShouldBe(RunStatus.Running);
        reopened.CompletedAt.ShouldBeNull();
        reopened.Error.ShouldBeNull();
    }

    [Fact]
    public async Task A_cancel_request_closes_a_row_its_job_continues_for_good()
    {
        // Somebody cancels a run whose worker stopped: the request is taken, and from then on the row is closed like any
        // cancelled row. The next attempt's start leaves it as it is, and a close says it changed nothing.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(Interrupted(runId));

        (await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow)).ShouldBeTrue("the row's job still runs it, so a request reaches it");

        (await Store.StartRunAsync(TestData.Run(runId))).Status.ShouldBe(RunStatus.Canceled);
        (await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Completed, CompletedAt = DateTimeOffset.UtcNow }))
            .ShouldBeFalse();

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Canceled);
        row.CancelRequestedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_cancel_request_does_not_reach_a_canceled_row_nobody_continues()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Canceled, CompletedAt = DateTimeOffset.UtcNow });

        (await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow)).ShouldBeFalse();
        (await Store.GetRunAsync(runId))!.CancelRequestedAt.ShouldBeNull();
    }

    [Fact]
    public async Task StartRunAsync_on_another_tenants_canceled_row_throws_and_leaves_it_as_it_is()
    {
        // The tenant rule comes first: a cancelled row of another tenant is not handed back as if it were the caller's.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId, "tenant-a-agent"));
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Canceled, CompletedAt = DateTimeOffset.UtcNow });

        AmbientTenant.TenantId = TenantB;

        await Should.ThrowAsync<TraconException>(async () => await Store.StartRunAsync(TestData.Run(runId, "tenant-b-agent")));

        AmbientTenant.TenantId = TenantA;

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Canceled);
        row.AgentName.ShouldBe("tenant-a-agent");
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Canceled)]
    public async Task CompleteRunAsync_leaves_a_closed_row_as_it_is_and_says_false(RunStatus closedAs)
    {
        // The first close wins. A second closer (an orphan sweep, a cancel on another instance, the runner itself) learns
        // that it changed nothing, and the row keeps the status, the time and the error of the first.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var firstAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await Store.StartRunAsync(TestData.Run(runId));

        (await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = closedAs,
            CompletedAt = firstAt,
            EventCount = 3,
            Error = closedAs == RunStatus.Failed ? new RunError { Type = "first", Message = "the first close" } : null,
        })).ShouldBeTrue("the first close writes the row");

        var second = closedAs == RunStatus.Failed ? RunStatus.Canceled : RunStatus.Failed;

        (await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = second,
            CompletedAt = DateTimeOffset.UtcNow,
            EventCount = 9,
            Error = new RunError { Type = "second", Message = "the second close" },
        })).ShouldBeFalse();

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(closedAs);
        row.EventCount.ShouldBe(3);
        row.CompletedAt!.Value.ShouldBe(firstAt, CancelTimeTolerance);
        (row.Error?.Type).ShouldBe(closedAs == RunStatus.Failed ? "first" : null);
    }

    [Fact]
    public async Task CompleteRunAsync_writes_over_a_canceled_row_its_job_continues()
    {
        // The worker that lost the lease may close the row after the worker that holds the job opened it again; the close
        // of the attempt that holds the job must still land.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(Interrupted(runId));

        (await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Completed, CompletedAt = DateTimeOffset.UtcNow }))
            .ShouldBeTrue();

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Completed);
        row.Error.ShouldBeNull();
    }

    [Fact]
    public async Task CompleteRunAsync_throws_for_a_closed_row_of_another_tenant()
    {
        // A closed row of another tenant is not a closed row to the caller: it is no row, and the call throws as it does
        // for a missing run.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Completed, CompletedAt = DateTimeOffset.UtcNow });

        await Should.ThrowAsync<TraconException>(async () => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = TenantB,
        }));

        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task CompleteRunAsync_two_closers_at_once_one_wins()
    {
        // Many rows, each closed twice from threads released together: exactly one close of each row says it wrote, and the
        // row reads the status of that one. A check that is not part of the write lets both say they wrote.
        AmbientTenant.TenantId = TenantA;

        const int Runs = 8;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var runIds = Enumerable.Range(0, Runs).Select(static _ => TraconId.NewId()).ToArray();
            var wrote = new bool[Runs * 2];

            foreach (var runId in runIds)
            {
                await Store.StartRunAsync(TestData.Run(runId));
            }

            SimultaneousCalls.Run(
                Runs * 2,
                index =>
                {
                    wrote[index] = Store.CompleteRunAsync(new RunCompletion
                    {
                        RunId = runIds[index % Runs],
                        Status = index < Runs ? RunStatus.Canceled : RunStatus.Failed,
                        CompletedAt = DateTimeOffset.UtcNow,
                    }).AsTask().GetAwaiter().GetResult();
                });

            for (var run = 0; run < Runs; run++)
            {
                var canceledWon = wrote[run];
                var failedWon = wrote[run + Runs];

                (canceledWon ^ failedWon).ShouldBeTrue($"round {round}: exactly one close of a row says it wrote");
                (await Store.GetRunAsync(runIds[run]))!.Status.ShouldBe(canceledWon ? RunStatus.Canceled : RunStatus.Failed, $"round {round}: the row reads the close that won");
            }
        }
    }

    private static RunCompletion Interrupted(Guid runId) => new()
    {
        RunId = runId,
        Status = RunStatus.Canceled,
        CompletedAt = DateTimeOffset.UtcNow,
        Error = new RunError { Type = TraconErrorTypes.Interrupted, Message = "The host stopped while this run was executing." },
    };
}
