using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The user and labels of a run queued from host code: the request's own, the ambient ones, and what the row and the job
/// carry to the worker.
/// </summary>
public sealed class WorkflowRunQueueAttributionTests
{
    private static readonly IReadOnlyDictionary<string, string> EpisodeSeven =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7", ["team"] = "audio" };

    [Fact]
    public async Task The_labels_of_the_request_are_on_the_queued_row_and_in_the_job_and_survive_the_workers_own_write()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, UserId = "ada", Labels = EpisodeSeven });

        var row = (await RunAsync(host, queued.RunId)).ShouldNotBeNull();

        row.UserId.ShouldBe("ada");
        row.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);

        var job = (await JobAsync(host, queued.RunId)).ShouldNotBeNull();

        job.Payload.GetProperty("userId").GetString().ShouldBe("ada");
        job.Payload.GetProperty("labels").GetProperty("episode").GetString().ShouldBe("7");
        job.Payload.GetProperty("labels").GetProperty("team").GetString().ShouldBe("audio");

        // The worker sees no request: its own write must not erase what the queue recorded.
        var leased = await LeaseAsync(host, "worker", TimeSpan.FromMinutes(5));

        await RunAttemptAsync(host, leased, "worker");

        var finished = await WaitForStatusAsync(host, queued.RunId, RunStatus.Completed);

        finished.UserId.ShouldBe("ada");
        finished.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);
    }

    [Fact]
    public async Task The_request_wins_over_the_ambient_attribution_and_the_ambient_fills_what_the_request_leaves_out()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var ambient = new Dictionary<string, string>(StringComparer.Ordinal) { ["origin"] = "ambient" };

        using var scope = AmbientRunAttributionScope.Begin("grace", ambient);

        var named = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, UserId = "ada", Labels = EpisodeSeven });

        var onlyLabels = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Labels = EpisodeSeven });
        var nothing = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });

        var namedRow = (await RunAsync(host, named.RunId))!;
        var labelsRow = (await RunAsync(host, onlyLabels.RunId))!;
        var ambientRow = (await RunAsync(host, nothing.RunId))!;

        namedRow.UserId.ShouldBe("ada");
        namedRow.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);

        labelsRow.UserId.ShouldBe("grace", "the user is the ambient one when the request names none");
        labelsRow.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);

        ambientRow.UserId.ShouldBe("grace");
        ambientRow.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("origin", "ambient");
    }

    /// <summary>An empty set is the same as none: it does not switch the ambient labels off.</summary>
    [Fact]
    public async Task An_empty_label_set_takes_the_ambient_labels()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        using var scope = AmbientRunAttributionScope.Begin(null, new Dictionary<string, string>(StringComparer.Ordinal) { ["origin"] = "ambient" });

        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Labels = new Dictionary<string, string>(StringComparer.Ordinal) });

        (await RunAsync(host, queued.RunId))!.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("origin", "ambient");
    }

    /// <summary>A label set over its limits is refused, never trimmed to fit, and nothing is written.</summary>
    [Fact]
    public async Task A_label_set_over_its_limits_is_refused_and_nothing_is_written()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var tooMany = Enumerable.Range(0, RunLabels.MaxCount + 1)
            .ToDictionary(static index => $"key{index}", static index => $"value{index}", StringComparer.Ordinal);

        var refused = await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Labels = tooMany }));

        refused.Message.ShouldContain("never trimmed", Case.Sensitive);

        await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest
                {
                    WorkflowName = Recoverable,
                    Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = new string('v', RunLabels.MaxValueLength + 1) },
                }));

        await Should.ThrowAsync<ArgumentException>(
            () => EnqueueRunAsync(
                host,
                new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, UserId = new string('u', RunLabels.MaxUserIdLength + 1) }));

        (await JobsOfAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    /// <summary>The row carries a copy: the caller's dictionary may be a live object that changes later.</summary>
    [Fact]
    public async Task The_labels_are_copied_so_a_later_change_to_the_callers_dictionary_changes_nothing()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var live = new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" };
        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable, Labels = live });

        live["episode"] = "8";
        live["extra"] = "late";

        (await RunAsync(host, queued.RunId))!.Labels.ShouldNotBeNull().ShouldBe(new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" });
    }

    /// <summary>An identity pipeline that throws costs the run its attribution, never the run.</summary>
    [Fact]
    public async Task An_identity_pipeline_that_throws_records_the_run_with_no_attribution_and_still_queues_it()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(
            probe,
            runWorker: false,
            configureServices: static services => services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext, ThrowingAttribution>()));
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var queued = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = Recoverable });
        var row = (await RunAsync(host, queued.RunId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Queued);
        row.UserId.ShouldBeNull();
        row.Labels.ShouldBeNull();
        (await JobAsync(host, queued.RunId)).ShouldNotBeNull();
    }

    private sealed class ThrowingAttribution : IRunAttributionContext
    {
        public string? UserId => throw new InvalidOperationException("the identity pipeline is down");

        public IReadOnlyDictionary<string, string>? Labels => throw new InvalidOperationException("the identity pipeline is down");
    }
}
