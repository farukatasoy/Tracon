using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>POST /api/jobs/{id}/cancel</c> closes the eval run of an eval job it cancels as <c>Cancelled</c>.
/// </summary>
/// <remarks>
/// A job cancelled before any worker leased it never reaches a worker, and the worker was the only writer that closed an
/// eval run its handler did not: the run stayed <c>Pending</c> for ever, and a client polling it to its end waited for
/// ever. The worker here leases no lane the eval job is queued in, so the job is still waiting when it is cancelled.
/// </remarks>
public sealed class JobCancelEvalRunTests
{
    private const string AgentName = "cancelled-agent";
    private const string SuiteName = "cancelled-suite";

    [Fact]
    public async Task Cancelling_a_pending_eval_job_closes_its_run_cancelled()
    {
        await using var host = await StartAsync();
        await SaveSuiteAsync(host);
        var (runId, jobId) = await TriggerAsync(host);

        await CancelAsync(host, jobId, HttpStatusCode.NoContent);

        var run = await ReadRunAsync(host, runId);

        run.GetProperty("status").GetString().ShouldBe("Cancelled");
        run.GetProperty("passed").GetInt32().ShouldBe(0);
        run.GetProperty("failed").GetInt32().ShouldBe(0);
        run.GetProperty("total").GetInt32().ShouldBe(2);
        run.GetProperty("completedAt").ValueKind.ShouldNotBe(JsonValueKind.Null);
    }

    /// <summary>A job between two attempts is Pending while its run is Running (the first attempt opened it).</summary>
    [Fact]
    public async Task Cancelling_an_eval_job_between_attempts_closes_its_running_run_cancelled()
    {
        await using var host = await StartAsync();
        await SaveSuiteAsync(host);
        var (runId, jobId) = await TriggerAsync(host);

        await host.Services.GetRequiredService<IEvalStore>().MarkRunRunningAsync(runId, agentVersion: null, modelId: null, TestContext.Current.CancellationToken);

        await CancelAsync(host, jobId, HttpStatusCode.NoContent);

        (await ReadRunAsync(host, runId)).GetProperty("status").GetString().ShouldBe("Cancelled");
    }

    [Fact]
    public async Task Cancelling_a_non_eval_job_touches_no_eval_run()
    {
        var calls = 0;

        await using var host = await StartAsync(services => services.AddSingleton<IEvalStore>(new HookedEvalStore(
            new InMemoryEvalStore(),
            static (_, _) => Task.CompletedTask,
            _ =>
            {
                Interlocked.Increment(ref calls);

                return Task.CompletedTask;
            })));
        await SaveSuiteAsync(host);
        var (runId, _) = await TriggerAsync(host);

        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var other = await host.Services.GetRequiredService<IJobStore>().EnqueueAsync(
            new JobRecord
            {
                Id = TraconId.NewId(),
                TenantId = tenant,
                HandlerKey = JobHandlerKeys.AgentBatch,
                TargetName = AgentName,
                Status = JobStatus.Pending,
                ScheduledFor = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            ["one"],
            TestContext.Current.CancellationToken);

        await CancelAsync(host, other.Id, HttpStatusCode.NoContent);

        calls.ShouldBe(0, "a job with no eval run closes none");
        (await ReadRunAsync(host, runId)).GetProperty("status").GetString().ShouldBe("Pending");
    }

    [Fact]
    public async Task A_cancel_whose_eval_close_fails_still_answers_204()
    {
        await using var host = await StartAsync(services => services.AddSingleton<IEvalStore>(new HookedEvalStore(
            new InMemoryEvalStore(),
            static (_, _) => Task.CompletedTask,
            static _ => throw new InvalidOperationException("the eval store is unavailable"))));
        await SaveSuiteAsync(host);
        var (runId, jobId) = await TriggerAsync(host);

        await CancelAsync(host, jobId, HttpStatusCode.NoContent);

        (await host.Services.GetRequiredService<IJobStore>().GetAsync(
                host.Services.GetRequiredService<ITenantContext>().TenantId,
                jobId,
                TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Status.ShouldBe(JobStatus.Cancelled, "the cancel happened");
        (await ReadRunAsync(host, runId)).GetProperty("status").GetString().ShouldBe("Pending", "the close failed and the run stays as it was");
        host.Logs.AllText.ShouldContain("its open eval run could not be closed");
    }

    [Fact]
    public async Task Another_tenants_eval_job_is_not_cancelled_and_its_run_stays_open()
    {
        await using var host = await StartAsync(tenancy: true);
        await SaveSuiteAsync(host, tenant: "acme");
        var (runId, jobId) = await TriggerAsync(host, tenant: "acme");

        await CancelAsync(host, jobId, HttpStatusCode.NotFound, tenant: "globex");

        (await ReadRunAsync(host, runId, tenant: "acme")).GetProperty("status").GetString().ShouldBe("Pending");
    }

    private static Task<TraconTestHost> StartAsync(Action<IServiceCollection>? services = null, bool tenancy = false)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(new FakeModelProvider("cancelled-model").RespondsWith("an answer"))
                    .AddAgent(TestData.Definition(AgentName) with { Model = new ModelBinding { Provider = "cancelled-model", Model = "cancelled-1" } });

                if (tenancy)
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                }

                // The eval job is queued in the default lane, which this host's worker does not lease.
                builder.UseScheduling(static options => options.Lanes = ["no-such-lane"]);
            },
            configureServices: services);

    private static HttpRequestMessage Request(HttpMethod method, string path, string? tenant, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        return request;
    }

    private static async Task SaveSuiteAsync(TraconTestHost host, string? tenant = null)
    {
        using (var request = Request(
                   HttpMethod.Put,
                   $"/tracon/api/evals/{SuiteName}",
                   tenant,
                   JsonContent.Create(new EvalSuiteSaveRequest
                   {
                       AgentName = AgentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   })))
        using (var saved = await host.Client.SendAsync(request, TestContext.Current.CancellationToken))
        {
            saved.EnsureSuccessStatusCode();
        }

        using var casesRequest = Request(
            HttpMethod.Put,
            $"/tracon/api/evals/{SuiteName}/cases",
            tenant,
            JsonContent.Create(new object[] { new { query = "first" }, new { query = "second" } }));
        using var cases = await host.Client.SendAsync(casesRequest, TestContext.Current.CancellationToken);

        cases.EnsureSuccessStatusCode();
    }

    private static async Task<(Guid RunId, Guid JobId)> TriggerAsync(TraconTestHost host, string? tenant = null)
    {
        using var request = Request(HttpMethod.Post, $"/tracon/api/evals/{SuiteName}/run", tenant, JsonContent.Create(new { }));
        using var triggered = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        triggered.EnsureSuccessStatusCode();

        var body = await TraconTestHost.ReadJsonAsync(triggered);

        return (body.GetProperty("id").GetGuid(), body.GetProperty("jobId").GetGuid());
    }

    private static async Task CancelAsync(TraconTestHost host, Guid jobId, HttpStatusCode expected, string? tenant = null)
    {
        using var request = Request(HttpMethod.Post, $"/tracon/api/jobs/{jobId}/cancel", tenant);
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(expected, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<JsonElement> ReadRunAsync(TraconTestHost host, Guid runId, string? tenant = null)
    {
        using var request = Request(HttpMethod.Get, $"/tracon/api/evals/runs/{runId}", tenant);
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("run");
    }
}
