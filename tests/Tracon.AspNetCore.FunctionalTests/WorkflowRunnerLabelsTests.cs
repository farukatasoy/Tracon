using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <see cref="WorkflowRunRequest.Labels"/>: a run started in process names its own domain labels, and they win over the
/// ambient ones.
/// </summary>
public sealed class WorkflowRunnerLabelsTests
{
    private static readonly IReadOnlyDictionary<string, string> EpisodeSeven =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" };

    [Fact]
    public async Task The_labels_of_the_request_are_on_the_run_and_win_over_the_ambient_ones()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        using (AmbientRunAttributionScope.Begin("grace", new Dictionary<string, string>(StringComparer.Ordinal) { ["origin"] = "ambient" }))
        {
            await RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, RunId = runId, Labels = EpisodeSeven });
        }

        var row = (await RunAsync(host, runId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Completed, row.Error?.Message);
        row.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);
        row.Labels.ShouldNotContainKey("origin");
        row.UserId.ShouldBe("grace", "the user is still the ambient one");
    }

    [Fact]
    public async Task A_run_that_names_no_labels_takes_the_ambient_ones_as_before()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        using (AmbientRunAttributionScope.Begin("grace", new Dictionary<string, string>(StringComparer.Ordinal) { ["origin"] = "ambient" }))
        {
            await RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, RunId = runId });
        }

        (await RunAsync(host, runId))!.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("origin", "ambient");
    }

    [Fact]
    public async Task A_run_with_no_ambient_attribution_carries_exactly_the_labels_it_named()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var runId = Guid.NewGuid();

        await RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, RunId = runId, Labels = EpisodeSeven });

        var row = (await RunAsync(host, runId)).ShouldNotBeNull();

        row.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);
        row.UserId.ShouldBeNull();
    }

    /// <summary>
    /// A resume on a stream follows the rule a queued resume follows: a caller that names no labels continues the labels of
    /// the run it continues, so the two ways of resuming leave the same row.
    /// </summary>
    [Fact]
    public async Task A_resume_on_a_stream_takes_the_labels_of_the_run_it_continues_when_the_caller_has_none()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var sourceId = Guid.NewGuid();

        await RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, RunId = sourceId, Labels = EpisodeSeven });

        var resumedId = Guid.NewGuid();

        await ResumeInProcessAsync(host, new WorkflowResumeRequest { RunId = sourceId, NewRunId = resumedId });

        var row = (await RunAsync(host, resumedId)).ShouldNotBeNull();

        row.Status.ShouldBe(RunStatus.Completed, row.Error?.Message);
        row.Labels.ShouldNotBeNull().ShouldBe(EpisodeSeven, ignoreOrder: true);
    }

    [Fact]
    public async Task A_resume_on_a_stream_takes_the_ambient_labels_and_not_the_sources_when_the_caller_has_them()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var sourceId = Guid.NewGuid();

        await RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, RunId = sourceId, Labels = EpisodeSeven });

        var resumedId = Guid.NewGuid();

        using (AmbientRunAttributionScope.Begin("grace", new Dictionary<string, string>(StringComparer.Ordinal) { ["operator"] = "grace" }))
        {
            await ResumeInProcessAsync(host, new WorkflowResumeRequest { RunId = sourceId, NewRunId = resumedId });
        }

        var row = (await RunAsync(host, resumedId)).ShouldNotBeNull();

        row.UserId.ShouldBe("grace");
        row.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("operator", "grace");
        row.Labels.ShouldNotContainKey("episode");
    }

    /// <summary>A set over the limits is refused when the stream is first read, with no run opened.</summary>
    [Fact]
    public async Task A_label_set_over_its_limits_is_refused_before_the_run_opens()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        var tooMany = Enumerable.Range(0, RunLabels.MaxCount + 1)
            .ToDictionary(static index => $"key{index}", static index => $"value{index}", StringComparer.Ordinal);

        var refused = await Should.ThrowAsync<TraconException>(
            () => RunInProcessAsync(host, new WorkflowRunRequest { WorkflowName = Recoverable, Labels = tooMany }));

        refused.Message.ShouldContain("never trimmed", Case.Sensitive);
        (await WorkflowRunsOfAsync(host)).ShouldBeEmpty();
    }

    private static async Task ResumeInProcessAsync(TraconTestHost host, WorkflowResumeRequest request)
    {
        await foreach (var runEvent in host.Services.GetRequiredService<IWorkflowRunner>().ResumeStreamingAsync(request))
        {
            _ = runEvent;
        }
    }

    private static async Task RunInProcessAsync(TraconTestHost host, WorkflowRunRequest request)
    {
        await foreach (var runEvent in host.Services.GetRequiredService<IWorkflowRunner>().RunStreamingAsync(request))
        {
            _ = runEvent;
        }
    }
}
