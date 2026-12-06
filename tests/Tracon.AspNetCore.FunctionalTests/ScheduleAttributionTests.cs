using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The runs a schedule starts belong to the caller who last saved it; a trigger by hand runs as its caller; a payload never
/// names the user; and a schedule for a key that carries one run never fires.
/// </summary>
/// <remarks>
/// <para>
/// An administrator used to type the user into the schedule's payload, and the worker copied it into the job. The runs were
/// recorded, charged against the quota and authorized as that user: one administrator could spend under another person's
/// name. The identity now comes from the host's own pipeline (<see cref="IRunAttributionContext"/>) when the schedule is
/// saved, and the worker writes it into the job over anything the payload says.
/// </para>
/// <para>
/// The host's context here reads the user from a request header and answers with a fixed service identity (<c>svc</c>)
/// outside a request, so a run that went to the context in the worker instead of the recorded user is visible. The cron
/// firing is driven by moving the stored row's next run time into the past; the worker polls every 20 ms.
/// </para>
/// </remarks>
public sealed class ScheduleAttributionTests
{
    private const string UserHeader = "X-Test-User";
    private const string TeamHeader = "X-Test-Team";
    private const string Agent = "writer";
    private const string Name = "nightly";
    private const string SuiteName = "nightly-suite";

    [Theory]
    [InlineData(JobHandlerKeys.AgentBatch, """{"items":["hello"],"userId":"bob"}""")]
    [InlineData(JobHandlerKeys.Workflow, """{"items":["hello"],"userId":"bob"}""")]
    [InlineData(JobHandlerKeys.Eval, """{"suiteName":"nightly-suite","userId":"bob"}""")]
    public async Task A_payload_that_names_a_user_is_refused_and_no_schedule_is_saved(string handlerKey, string payload)
    {
        await using var host = await StartAsync();

        using var saved = await SaveAsync(host, "ada", handlerKey, payload);

        saved.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .ShouldContain("The user a schedule runs as is the caller who saves it; remove 'userId' from the payload.");

        using var read = await host.Client.GetAsync(SchedulePath(), TestContext.Current.CancellationToken);
        read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_runs_belong_to_whoever_saved_the_schedule_last()
    {
        await using var host = await StartAsync();

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.AgentBatch, """{"items":["hello"],"labels":{"team":"payments"}}"""))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            var body = await TraconTestHost.ReadJsonAsync(saved);

            body.GetProperty("userId").GetString().ShouldBe("ada");
            body.GetProperty("createdBy").GetString().ShouldBe("actor-x", "the audit actor of the caller who created it, a different value");
        }

        var first = await FireAndReadRunAsync(host);

        first.UserId.ShouldBe("ada", "not the host's service identity, and not anyone the payload could name");
        first.Labels.ShouldNotBeNull()["team"].ShouldBe("payments", "the payload's labels are kept");

        using (var edited = await SaveAsync(host, "cem", JobHandlerKeys.AgentBatch, """{"items":["hello again"]}"""))
        {
            edited.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await TraconTestHost.ReadJsonAsync(edited)).GetProperty("createdBy").GetString().ShouldBe("actor-x");
        }

        using (var read = await host.Client.GetAsync(SchedulePath(), TestContext.Current.CancellationToken))
        {
            (await TraconTestHost.ReadJsonAsync(read)).GetProperty("userId").GetString().ShouldBe("cem");
        }

        (await FireAndReadRunAsync(host)).UserId.ShouldBe("cem", "the editor is the user the next run belongs to");
    }

    [Fact]
    public async Task A_trigger_runs_as_its_caller_and_refuses_a_body_that_names_a_user()
    {
        await using var host = await StartAsync();

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.AgentBatch, """{"items":["hello"],"labels":{"team":"payments"}}"""))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var refused = await TriggerAsync(host, "dan", """{"payload":{"items":["x"],"userId":"bob"}}"""))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("remove 'userId'");
        }

        using (var triggered = await TriggerAsync(host, "dan"))
        {
            triggered.StatusCode.ShouldBe(HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            var run = await ReadBatchRunAsync(host, (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid());

            run.UserId.ShouldBe("dan", "the person who pressed it, not the schedule's user");
            run.Labels.ShouldNotBeNull()["team"].ShouldBe("payments", "the schedule's labels without a body");
        }

        using (var withLabels = await TriggerAsync(host, "dan", """{"payload":{"items":["x"],"labels":{"team":"risk"}}}"""))
        {
            withLabels.StatusCode.ShouldBe(HttpStatusCode.OK);

            var run = await ReadBatchRunAsync(host, (await TraconTestHost.ReadJsonAsync(withLabels)).GetProperty("id").GetGuid());

            run.UserId.ShouldBe("dan");
            run.Labels.ShouldNotBeNull()["team"].ShouldBe("risk", "the body payload's labels");
        }
    }

    [Fact]
    public async Task A_host_with_no_attribution_context_saves_a_schedule_with_no_user()
    {
        await using var host = await StartAsync(context: ContextKind.None);

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.AgentBatch, """["hello"]"""))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await TraconTestHost.ReadJsonAsync(saved)).GetProperty("userId").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        (await FireAndReadRunAsync(host)).UserId.ShouldBeNull();
    }

    [Fact]
    public async Task A_context_that_throws_saves_a_schedule_with_no_user_and_logs_it()
    {
        await using var host = await StartAsync(context: ContextKind.Throwing);

        using var saved = await SaveAsync(host, "ada", JobHandlerKeys.AgentBatch, """["hello"]""");

        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TraconTestHost.ReadJsonAsync(saved)).GetProperty("userId").ValueKind.ShouldBe(JsonValueKind.Null);
        host.Logs.AllText.ShouldContain("The schedule is saved with no user");
    }

    [Fact]
    public async Task An_upgraded_schedule_whose_payload_names_a_user_runs_with_no_user()
    {
        await using var host = await StartAsync();

        // A row saved before the endpoint refused a payload user: the payload names one and the row records none.
        await WriteStoredAsync(host, JobHandlerKeys.AgentBatch, """{"items":["hello"],"userId":"bob"}""", userId: null);

        (await FireAndReadRunAsync(host)).UserId.ShouldBeNull("the stamp wrote no user over 'bob', and the host's 'svc' is not read");
    }

    [Fact]
    public async Task A_schedule_written_by_code_runs_as_the_user_the_code_set()
    {
        await using var host = await StartAsync();

        await WriteStoredAsync(host, JobHandlerKeys.AgentBatch, """{"items":["hello"],"userId":"bob"}""", userId: "reporting-service");

        (await FireAndReadRunAsync(host)).UserId.ShouldBe("reporting-service");
    }

    [Theory]
    [InlineData(JobHandlerKeys.AgentRun, null)]
    [InlineData(JobHandlerKeys.RunContinuation, null)]
    [InlineData(JobHandlerKeys.WorkflowRun, null)]
    [InlineData(JobHandlerKeys.ApprovalResume, """{"payload":{"approvalId":"00000000-0000-0000-0000-000000000001"}}""")]
    public async Task A_schedule_for_a_key_that_carries_one_run_cannot_be_triggered(string handlerKey, string? body)
    {
        await using var host = await StartAsync();

        await WriteStoredAsync(host, handlerKey, """{"runId":"00000000-0000-0000-0000-000000000001"}""", userId: "bob", due: false);

        using var triggered = await TriggerAsync(host, "dan", body);

        triggered.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("cannot be scheduled");
        (await JobsOfAsync(host)).ShouldBeEmpty();

        // The row stays for a person to see and delete.
        using (var read = await host.Client.GetAsync(SchedulePath(), TestContext.Current.CancellationToken))
        {
            read.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var deleted = await host.Client.DeleteAsync(SchedulePath(), TestContext.Current.CancellationToken);
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Another_tenants_administrator_neither_reads_nor_takes_over_a_schedule()
    {
        await using var host = await StartAsync(tenancy: true);

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.AgentBatch, """["hello"]""", tenant: "acme"))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var read = await SendAsync(host, HttpMethod.Get, SchedulePath(), "mallory", tenant: "globex"))
        {
            read.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var triggered = await SendAsync(host, HttpMethod.Post, SchedulePath() + "/trigger", "mallory", tenant: "globex"))
        {
            triggered.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        // The same name in another tenant is another schedule: acme's keeps its user.
        using (var other = await SaveAsync(host, "mallory", JobHandlerKeys.AgentBatch, """["hello"]""", tenant: "globex"))
        {
            other.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var kept = await SendAsync(host, HttpMethod.Get, SchedulePath(), "ada", tenant: "acme");
        (await TraconTestHost.ReadJsonAsync(kept)).GetProperty("userId").GetString().ShouldBe("ada");
    }

    [Fact]
    public async Task An_eval_schedule_runs_its_cases_as_whoever_saved_it_and_a_trigger_as_its_caller()
    {
        await using var host = await StartAsync();
        await SaveSuiteAsync(host);

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.Eval, $$$"""{"suiteName":"{{{SuiteName}}}","labels":{"team":"quality"}}"""))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        await DueAsync(host);

        var fired = await WaitForCaseRunsAsync(host, count: 1);

        fired.ShouldHaveSingleItem().UserId.ShouldBe("ada");
        fired[0].Labels.ShouldNotBeNull()["team"].ShouldBe("quality");

        using (var triggered = await TriggerAsync(host, "dan"))
        {
            triggered.StatusCode.ShouldBe(HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var both = await WaitForCaseRunsAsync(host, count: 2);

        both.Select(static run => run.UserId).ShouldBe(["ada", "dan"], ignoreOrder: true);
    }

    [Fact]
    public async Task A_trigger_refuses_eval_labels_the_save_endpoint_refuses()
    {
        await using var host = await StartAsync();
        await SaveSuiteAsync(host);

        using (var saved = await SaveAsync(host, "ada", JobHandlerKeys.Eval, $$$"""{"suiteName":"{{{SuiteName}}}"}"""))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var badLabels = $$$"""{"suiteName":"{{{SuiteName}}}","labels":{"team":1}}""";

        using (var refusedSave = await SaveAsync(host, "ada", JobHandlerKeys.Eval, badLabels))
        {
            refusedSave.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using var triggered = await TriggerAsync(host, "dan", $$"""{"payload":{{badLabels}}}""");

        triggered.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("attribution is not valid");
        (await JobsOfAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_eval_run_started_over_http_runs_its_cases_as_the_caller()
    {
        await using var host = await StartAsync();
        await SaveSuiteAsync(host);

        using var started = await SendAsync(host, HttpMethod.Post, $"/tracon/api/evals/{SuiteName}/run", "ada", team: "quality");

        started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var run = (await WaitForCaseRunsAsync(host, count: 1)).ShouldHaveSingleItem();

        run.UserId.ShouldBe("ada", "the case runs spend real tokens, so they are charged to the caller");
        run.Labels.ShouldNotBeNull()["team"].ShouldBe("quality");
    }

    private enum ContextKind
    {
        ServiceAccount,
        None,
        Throwing,
    }

    private static Task<TraconTestHost> StartAsync(ContextKind context = ContextKind.ServiceAccount, bool tenancy = false)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(new FakeModelProvider("schedule-model").RespondsWith("an answer"))
                    .AddAgent(TestData.Definition(Agent) with { Model = new ModelBinding { Provider = "schedule-model", Model = "schedule-1" } })
                    .UseWorkflows()
                    .UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));

                if (tenancy)
                {
                    builder.UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    });
                }
            },
            configureServices: services =>
            {
                services.AddHttpContextAccessor();
                services.Replace(ServiceDescriptor.Singleton<IAuditActorResolver>(new FixedActor("actor-x")));

                // Registered BEFORE Tracon's own TryAdd, the way a consumer binding its identity pipeline would.
                switch (context)
                {
                    case ContextKind.ServiceAccount:
                        services.AddSingleton<IRunAttributionContext>(static provider =>
                            new ServiceAccountAttribution(provider.GetRequiredService<IHttpContextAccessor>()));
                        break;
                    case ContextKind.Throwing:
                        services.AddSingleton<IRunAttributionContext>(new ThrowingAttribution());
                        break;
                }
            });

    private static string SchedulePath() => $"/tracon/api/schedules/{Name}";

    private static HttpRequestMessage Request(HttpMethod method, string path, string user, string? tenant = null, string? team = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative))
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(UserHeader, user);

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        if (team is not null)
        {
            request.Headers.Add(TeamHeader, team);
        }

        return request;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        TraconTestHost host,
        HttpMethod method,
        string path,
        string user,
        string? tenant = null,
        string? team = null,
        string? body = null)
    {
        using var request = Request(method, path, user, tenant, team, body);

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task<HttpResponseMessage> SaveAsync(TraconTestHost host, string user, string handlerKey, string payload, string? tenant = null)
        => SendAsync(
            host,
            HttpMethod.Put,
            SchedulePath(),
            user,
            tenant,
            body: $$"""{"handlerKey":"{{handlerKey}}","targetName":"{{(string.Equals(handlerKey, JobHandlerKeys.Workflow, StringComparison.Ordinal) ? "flow" : Agent)}}","cron":"0 3 * * *","payload":{{payload}},"enabled":true}""");

    private static Task<HttpResponseMessage> TriggerAsync(TraconTestHost host, string user, string? body = null)
        => SendAsync(host, HttpMethod.Post, SchedulePath() + "/trigger", user, body: body);

    private static string TenantOf(TraconTestHost host) => host.Services.GetRequiredService<ITenantContext>().TenantId;

    /// <summary>Writes a schedule straight to the store, as host code does or as an older build left it.</summary>
    private static async Task WriteStoredAsync(TraconTestHost host, string handlerKey, string payload, string? userId, bool due = true)
    {
        var now = DateTimeOffset.UtcNow;

        await host.Services.GetRequiredService<IJobScheduleStore>().SaveAsync(
            new JobSchedule
            {
                TenantId = TenantOf(host),
                Name = Name,
                HandlerKey = handlerKey,
                TargetName = Agent,
                Cron = "0 3 * * *",
                Enabled = due,
                Payload = JsonDocument.Parse(payload).RootElement.Clone(),
                NextRunAt = due ? now.AddMinutes(-1) : now.AddDays(1),
                UserId = userId,
                CreatedAt = now,
                UpdatedAt = now,
            },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Moves the stored schedule's next run into the past, so the worker fires it on its next poll.</summary>
    private static async Task DueAsync(TraconTestHost host)
    {
        var store = host.Services.GetRequiredService<IJobScheduleStore>();
        var schedule = (await store.GetAsync(TenantOf(host), Name, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        await store.SaveAsync(schedule with { NextRunAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, TestContext.Current.CancellationToken);
    }

    private static async Task<IReadOnlyList<JobRecord>> JobsOfAsync(TraconTestHost host)
    {
        var schedule = await host.Services.GetRequiredService<IJobScheduleStore>().GetAsync(TenantOf(host), Name, TestContext.Current.CancellationToken);

        return await host.Services.GetRequiredService<IJobStore>().QueryAsync(
            new JobQuery { TenantId = TenantOf(host), ScheduleId = schedule?.Id },
            TestContext.Current.CancellationToken);
    }

    /// <summary>Fires the schedule on the worker's cron path and reads the run of its newest job's item.</summary>
    private static async Task<RunRecord> FireAndReadRunAsync(TraconTestHost host)
    {
        var before = (await JobsOfAsync(host)).Select(static job => job.Id).ToHashSet();

        await DueAsync(host);

        var fired = await WaitUntil.ValueAsync(
            async () => (await JobsOfAsync(host)).FirstOrDefault(job => !before.Contains(job.Id)),
            static job => job is not null,
            "the worker to fire the due schedule");

        return await ReadBatchRunAsync(host, fired!.Id);
    }

    private static async Task<RunRecord> ReadBatchRunAsync(TraconTestHost host, Guid jobId)
    {
        var jobs = host.Services.GetRequiredService<IJobStore>();

        var item = await WaitUntil.ValueAsync(
            async () => (await jobs.ListItemsAsync(jobId, TestContext.Current.CancellationToken)) is [var first, ..] ? first : null,
            static current => current is { RunId: not null, Status: JobItemStatus.Completed or JobItemStatus.Failed },
            "the job's item to run");

        return await host.WaitForTerminalRunAsync(item!.RunId!.Value);
    }

    private static async Task SaveSuiteAsync(TraconTestHost host)
    {
        using (var saved = await SendAsync(
                   host,
                   HttpMethod.Put,
                   $"/tracon/api/evals/{SuiteName}",
                   "ada",
                   body: $$"""{"agentName":"{{Agent}}","checks":[{"kind":"nonEmpty","minLength":1}]}"""))
        {
            saved.EnsureSuccessStatusCode();
        }

        using var cases = await SendAsync(host, HttpMethod.Put, $"/tracon/api/evals/{SuiteName}/cases", "ada", body: """[{"query":"question 1"}]""");
        cases.EnsureSuccessStatusCode();
    }

    private static async Task<IReadOnlyList<RunRecord>> WaitForCaseRunsAsync(TraconTestHost host, int count)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        return await WaitUntil.ValueAsync(
            async () => (IReadOnlyList<RunRecord>)[.. (await runs.QueryRunsAsync(new RunQuery { Take = 50 }, TestContext.Current.CancellationToken))
                .Where(static run => string.Equals(run.AgentName, Agent, StringComparison.Ordinal) && run.Status is RunStatus.Completed or RunStatus.Failed)],
            current => current.Count >= count,
            "the eval's case runs to finish");
    }

    /// <summary>The user of the request's header; outside a request, a fixed service identity. Never the ambient scope.</summary>
    private sealed class ServiceAccountAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext is { } http
            ? http.Request.Headers.TryGetValue(UserHeader, out var user) ? user.ToString() : null
            : "svc";

        public IReadOnlyDictionary<string, string>? Labels => accessor.HttpContext is { } http
            && http.Request.Headers.TryGetValue(TeamHeader, out var team)
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = team.ToString() }
                : null;
    }

    private sealed class ThrowingAttribution : IRunAttributionContext
    {
        public string? UserId => throw new InvalidOperationException("the identity pipeline is down");

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    private sealed class FixedActor(string actor) : IAuditActorResolver
    {
        public string? Resolve() => actor;
    }
}
