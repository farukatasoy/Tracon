using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The queue decides and the HTTP API says it: every kind of refusal has one status, written in one place, and the
/// queued HTTP endpoints answer what the service threw.
/// </summary>
public sealed class WorkflowQueueRefusalMappingTests
{
    [Theory]
    [InlineData(WorkflowQueueRefusal.NotFound, 404)]
    [InlineData(WorkflowQueueRefusal.Invalid, 400)]
    [InlineData(WorkflowQueueRefusal.Conflict, 409)]
    [InlineData(WorkflowQueueRefusal.NotSupported, 501)]
    [InlineData(WorkflowQueueRefusal.Draining, 503)]
    [InlineData(WorkflowQueueRefusal.Misconfigured, 500)]
    public void Every_kind_of_refusal_has_the_status_the_http_api_always_answered_it_with(WorkflowQueueRefusal reason, int status)
        => WorkflowQueueRefusals.StatusFor(reason).ShouldBe(status);

    /// <summary>A kind added without a status would be answered 500 by accident; this fails first.</summary>
    [Fact]
    public void No_kind_of_refusal_is_left_without_a_decision()
    {
        var decided = new[]
        {
            WorkflowQueueRefusal.NotFound,
            WorkflowQueueRefusal.Invalid,
            WorkflowQueueRefusal.Conflict,
            WorkflowQueueRefusal.NotSupported,
            WorkflowQueueRefusal.Draining,
            WorkflowQueueRefusal.Misconfigured,
        };

        Enum.GetValues<WorkflowQueueRefusal>().ShouldBe(decided, ignoreOrder: true);
    }

    [Fact]
    public void A_refusal_becomes_a_problem_with_its_own_title_and_detail()
    {
        var problem = new TraconWorkflowQueueException(WorkflowQueueRefusal.Conflict, "the detail", title: "the title").ToProblem();

        problem.StatusCode.ShouldBe(409);
        problem.ProblemDetails.Title.ShouldBe("the title");
        problem.ProblemDetails.Detail.ShouldBe("the detail");
    }

    [Fact]
    public void The_public_constructor_gives_a_refusal_a_title_of_its_kind()
    {
        new TraconWorkflowQueueException(WorkflowQueueRefusal.NotFound, "x").Title.ShouldNotBeNullOrWhiteSpace();
        new TraconWorkflowQueueException(WorkflowQueueRefusal.NotFound, "x").ErrorType.ShouldBe(TraconErrorTypes.WorkflowQueueRefused);
    }

    /// <summary>
    /// The queued endpoints answer the refusal the service threw, with the status of its kind: a sample of each decision
    /// that is judged in the service.
    /// </summary>
    [Fact]
    public async Task The_queued_endpoints_answer_the_services_refusals_with_their_statuses()
    {
        var probe = new RecoveryProbe();
        await using var host = await StartAsync(probe, runWorker: false);
        await using var lifetime = probe;
        await SaveRecoverableInStoreAsync(host);

        // 404: the source run does not exist.
        using (var unknown = await PostAsync(host, $"/api/workflows/runs/{Guid.NewGuid()}/resume", new WorkflowResumeHttpRequest()))
        {
            unknown.StatusCode.ShouldBe(System.Net.HttpStatusCode.NotFound);
            (await TraconTestHost.ReadJsonAsync(unknown)).GetProperty("title").GetString().ShouldBe("Run not found");
        }

        // 409: the source run is still queued.
        using var started = await PostAsync(host, $"/api/workflows/{Recoverable}/run", new WorkflowRunHttpRequest { Message = "episode 7" });
        var sourceId = await AcceptedRunIdAsync(started);

        using (var busy = await PostAsync(host, $"/api/workflows/runs/{sourceId}/resume", new WorkflowResumeHttpRequest()))
        {
            busy.StatusCode.ShouldBe(System.Net.HttpStatusCode.Conflict);
            (await TraconTestHost.ReadJsonAsync(busy)).GetProperty("title").GetString().ShouldBe("Run is in progress");
        }

        // 400: the answer cannot be applied to a run that does not wait.
        using (var invalid = await PostAsync(host, $"/api/workflows/runs/{sourceId}/respond", new { requestId = "any", approved = true }))
        {
            invalid.StatusCode.ShouldBe(System.Net.HttpStatusCode.BadRequest);
            (await TraconTestHost.ReadJsonAsync(invalid)).GetProperty("title").GetString().ShouldBe("Response invalid");
        }
    }
}
