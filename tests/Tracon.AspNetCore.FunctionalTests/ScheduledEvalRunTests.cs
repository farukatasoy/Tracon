using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An eval schedule fired through <c>POST /api/schedules/{name}/trigger</c> opens its eval run before its job and queues
/// one item per case of the suite, like <c>POST /api/evals/{name}/run</c>.
/// </summary>
/// <remarks>
/// <para>
/// The trigger used to queue the job with the schedule's payload as its only item and opened no eval run. The handler
/// found no row for the job and failed it on every attempt; and with a row, the single item was no case, so no case ran.
/// </para>
/// </remarks>
public sealed class ScheduledEvalRunTests
{
    private const string AgentName = "scheduled-agent";
    private const string SuiteName = "scheduled-suite";
    private const string ScheduleName = "nightly-eval";

    [Fact]
    public async Task A_triggered_eval_schedule_opens_a_run_and_completes_it()
    {
        await using var host = await StartAsync(withWorker: true);
        await SaveSuiteAsync(host, SuiteName, caseCount: 2);
        var scheduleId = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}"}""");

        var job = await TriggerAsync(host);

        job.GetProperty("scheduleId").GetGuid().ShouldBe(scheduleId);

        var jobId = job.GetProperty("id").GetGuid();
        var detail = await ReadJobAsync(host, jobId);

        detail.GetProperty("items").GetArrayLength().ShouldBe(2, "one item per case of the suite");

        var finished = await WaitUntil.ValueAsync(
            () => ReadRunsAsync(host, SuiteName),
            static runs => runs.Count == 1 && runs[0].GetProperty("status").GetString() is "Completed" or "Failed",
            "the scheduled eval run to end");

        var run = finished.ShouldHaveSingleItem();

        run.GetProperty("status").GetString().ShouldBe("Completed");
        run.GetProperty("jobId").GetGuid().ShouldBe(jobId);
        run.GetProperty("total").GetInt32().ShouldBe(2);
        (run.GetProperty("passed").GetInt32() + run.GetProperty("failed").GetInt32()).ShouldBe(2);
        run.GetProperty("passed").GetInt32().ShouldBe(2, "every case ran against the agent and passed its check");
    }

    [Fact]
    public async Task A_triggered_payloads_modelId_is_the_model_its_cases_run()
    {
        var models = new FakeModelProvider("scheduled-model").RespondsWith("an answer");
        await using var host = await StartAsync(withWorker: true, models: models);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1);
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}","modelId":"scheduled-2"}""");

        _ = await TriggerAsync(host);

        var finished = await WaitUntil.ValueAsync(
            () => ReadRunsAsync(host, SuiteName),
            static runs => runs.Count == 1 && runs[0].GetProperty("status").GetString() is "Completed" or "Failed",
            "the scheduled eval run to end");

        finished[0].GetProperty("modelId").GetString().ShouldBe("scheduled-2");
        models.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().ModelId.ShouldBe("scheduled-2");
    }

    [Fact]
    public async Task A_trigger_payload_overrides_the_schedules_suite()
    {
        await using var host = await StartAsync(withWorker: false);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1);
        await SaveSuiteAsync(host, "other-suite", caseCount: 3);
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}"}""");

        var job = await TriggerAsync(host, """{"payload":{"suiteName":"other-suite"}}""");

        (await ReadRunsAsync(host, SuiteName)).ShouldBeEmpty();

        var run = (await ReadRunsAsync(host, "other-suite")).ShouldHaveSingleItem();

        run.GetProperty("total").GetInt32().ShouldBe(3);
        run.GetProperty("jobId").GetGuid().ShouldBe(job.GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("""{"suiteName":"missing-suite"}""", "missing-suite")]
    [InlineData("""{"suiteName":"empty-suite"}""", "no cases")]
    [InlineData("""{"suiteName":"scheduled-suite","agentVersion":42}""", "no version history")]
    [InlineData("""{"modelId":"x"}""", "suiteName")]
    [InlineData("""["a","b"]""", "suiteName")]
    [InlineData("""{"suiteName":"scheduled-suite","numRepetitions":1.5}""", "whole numbers")]
    public async Task A_trigger_the_starter_refuses_is_a_400_and_writes_nothing(string payload, string detail)
    {
        await using var host = await StartAsync(withWorker: false);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1);
        await SaveSuiteAsync(host, "empty-suite", caseCount: 0);
        _ = await SaveScheduleAsync(host, payload);

        using var response = await host.Client.PostAsync(
            new Uri($"/tracon/api/schedules/{ScheduleName}/trigger", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);

        problem.GetProperty("title").GetString().ShouldBe("Trigger failed");
        problem.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain(detail);

        (await ReadRunsAsync(host, SuiteName)).ShouldBeEmpty();
        (await ReadRunsAsync(host, "empty-suite")).ShouldBeEmpty();
        (await QueryEvalJobsAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_trigger_that_names_a_model_for_a_factory_agent_is_a_400_and_writes_nothing()
    {
        await using var host = await StartAsync(withWorker: false);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1, agent: "factory-agent");
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}","modelId":"scheduled-2"}""");

        using var response = await host.Client.PostAsync(
            new Uri($"/tracon/api/schedules/{ScheduleName}/trigger", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("no definition");
        (await ReadRunsAsync(host, SuiteName)).ShouldBeEmpty();
        (await QueryEvalJobsAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_suite_over_the_item_limit_is_a_400_and_writes_nothing()
    {
        await using var host = await StartAsync(withWorker: false, maxItemsPerJob: 2);
        await SaveSuiteAsync(host, SuiteName, caseCount: 3);
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}"}""");

        using var response = await host.Client.PostAsync(
            new Uri($"/tracon/api/schedules/{ScheduleName}/trigger", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("at most 2");
        (await ReadRunsAsync(host, SuiteName)).ShouldBeEmpty();
        (await QueryEvalJobsAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_schedule_reads_its_own_tenants_suite()
    {
        await using var host = await StartAsync(withWorker: false, tenancy: true);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1, tenant: "acme");
        await SaveSuiteAsync(host, SuiteName, caseCount: 3, tenant: "globex");
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}"}""", tenant: "globex");

        _ = await TriggerAsync(host, tenant: "globex");

        (await ReadRunsAsync(host, SuiteName, tenant: "acme")).ShouldBeEmpty();
        (await ReadRunsAsync(host, SuiteName, tenant: "globex")).ShouldHaveSingleItem().GetProperty("total").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task A_scheduled_eval_job_cancelled_before_a_worker_leases_it_closes_its_run_cancelled()
    {
        await using var host = await StartAsync(withWorker: false);
        await SaveSuiteAsync(host, SuiteName, caseCount: 1);
        _ = await SaveScheduleAsync(host, $$"""{"suiteName":"{{SuiteName}}"}""");

        var jobId = (await TriggerAsync(host)).GetProperty("id").GetGuid();

        using (var cancelled = await host.Client.PostAsync(
                   new Uri($"/tracon/api/jobs/{jobId}/cancel", UriKind.Relative),
                   content: null,
                   TestContext.Current.CancellationToken))
        {
            cancelled.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ReadRunsAsync(host, SuiteName)).ShouldHaveSingleItem().GetProperty("status").GetString().ShouldBe("Cancelled");
    }

    private static Task<TraconTestHost> StartAsync(bool withWorker, bool tenancy = false, int? maxItemsPerJob = null, FakeModelProvider? models = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(models ?? new FakeModelProvider("scheduled-model").RespondsWith("an answer"))
                    .AddAgent(TestData.Definition(AgentName) with { Model = new ModelBinding { Provider = "scheduled-model", Model = "scheduled-1" } })
                    .AddAgent("factory-agent", static services => throw new NotSupportedException("A refused schedule builds no agent."));

                if (tenancy)
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                }

                builder.UseScheduling(options =>
                {
                    options.PollInterval = TimeSpan.FromMilliseconds(20);

                    if (!withWorker)
                    {
                        // No lane this host's worker leases: a queued job stays Pending.
                        options.Lanes = ["no-such-lane"];
                    }

                    if (maxItemsPerJob is { } max)
                    {
                        options.MaxItemsPerJob = max;
                    }
                });
            });

    private static HttpRequestMessage Request(HttpMethod method, string path, string? tenant, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        return request;
    }

    private static async Task SaveSuiteAsync(TraconTestHost host, string suite, int caseCount, string? tenant = null, string agent = AgentName)
    {
        using (var request = Request(
                   HttpMethod.Put,
                   $"/tracon/api/evals/{suite}",
                   tenant,
                   JsonContent.Create(new EvalSuiteSaveRequest
                   {
                       AgentName = agent,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   })))
        using (var saved = await host.Client.SendAsync(request, TestContext.Current.CancellationToken))
        {
            saved.EnsureSuccessStatusCode();
        }

        if (caseCount == 0)
        {
            return;
        }

        using var casesRequest = Request(
            HttpMethod.Put,
            $"/tracon/api/evals/{suite}/cases",
            tenant,
            JsonContent.Create(Enumerable.Range(1, caseCount).Select(static index => new { query = $"question {index}" }).ToArray()));
        using var cases = await host.Client.SendAsync(casesRequest, TestContext.Current.CancellationToken);

        cases.EnsureSuccessStatusCode();
    }

    private static async Task<Guid> SaveScheduleAsync(TraconTestHost host, string payload, string? tenant = null)
    {
        using var request = Request(
            HttpMethod.Put,
            $"/tracon/api/schedules/{ScheduleName}",
            tenant,
            new StringContent(
                $$"""{"handlerKey":"{{JobHandlerKeys.Eval}}","targetName":"{{AgentName}}","payload":{{payload}},"enabled":false}""",
                System.Text.Encoding.UTF8,
                "application/json"));
        using var saved = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return (await TraconTestHost.ReadJsonAsync(saved)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> TriggerAsync(TraconTestHost host, string? body = null, string? tenant = null)
    {
        using var request = Request(
            HttpMethod.Post,
            $"/tracon/api/schedules/{ScheduleName}/trigger",
            tenant,
            body is null ? null : new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        using var triggered = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        triggered.StatusCode.ShouldBe(HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await TraconTestHost.ReadJsonAsync(triggered);
    }

    private static async Task<JsonElement> ReadJobAsync(TraconTestHost host, Guid jobId)
    {
        using var response = await host.Client.GetAsync(
            new Uri($"/tracon/api/jobs/{jobId}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<IReadOnlyList<JsonElement>> ReadRunsAsync(TraconTestHost host, string suite, string? tenant = null)
    {
        using var request = Request(HttpMethod.Get, $"/tracon/api/evals/{suite}/runs", tenant);
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray()];
    }

    private static async Task<IReadOnlyList<JobRecord>> QueryEvalJobsAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IJobStore>().QueryAsync(
            new JobQuery
            {
                TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
                HandlerKey = JobHandlerKeys.Eval,
            },
            TestContext.Current.CancellationToken);
}
