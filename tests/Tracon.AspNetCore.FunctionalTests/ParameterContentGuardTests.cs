using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A parameter value a caller supplies is written into the agent's instructions, so the content guards read it before
/// it gets there, on every path that binds values: run, queue, batch, evaluation, replay, approval resume, workflow
/// step, the workflow run itself and resolving an agent in code. (The crash continuation is in
/// <see cref="RunContinuationTests"/>, a code workflow's nodes and answers in <see cref="CodeWorkflowParameterTests"/>.)
/// </summary>
public sealed class ParameterContentGuardTests
{
    private const string AgentName = "greeter";
    private const string ProviderName = "param-guard-model";
    private const string Model = "greet-1";

    /// <summary>The part of a blocked value nothing may keep: not the answer, the log, an event or a row.</summary>
    private const string Private = "zq-private-tail";

    private const string BlockedValue = $"{ScriptedContentGuard.BlockedTerm} {Private}";

    [Fact]
    public async Task A_blocked_value_is_a_422_with_a_failed_run_and_the_value_is_kept_nowhere()
    {
        using var database = new TempSqliteDatabase("parameter-guard-block");
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, guard, database);

        using var response = await PostAsync(host, BlockedValue);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, body);

        var problem = JsonDocument.Parse(body).RootElement;
        problem.GetProperty("errorType").GetString().ShouldBe(TraconErrorTypes.ContentBlocked);
        problem.GetProperty("guard").GetString().ShouldBe("scripted");
        problem.GetProperty("rule").GetString().ShouldBe("blocked-term");
        body.ShouldNotContain(Private, Case.Sensitive);
        model.Requests.ShouldBeEmpty();

        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = (await runs.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
        run.Error.Message.ShouldNotContain(Private, Case.Sensitive);

        var events = await EventsAsync(host, run.Id);
        events.Select(static runEvent => runEvent.Type).ShouldContain(RunEventType.ContentBlocked);
        events.ShouldAllBe(static runEvent => !$"{runEvent.Text}{runEvent.Payload}".Contains(Private, StringComparison.Ordinal));

        (await RecordedAsync(host, run.Id)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("customer", "[content_blocked]");

        var audit = await host.Client.GetStringAsync(
            new Uri("/tracon/api/audit?action=content.blocked", UriKind.Relative),
            TestContext.Current.CancellationToken);
        audit.ShouldContain($"run:{run.Id}", Case.Sensitive);
        audit.ShouldNotContain(Private, Case.Sensitive);

        host.Logs.AllText.ShouldNotContain(Private, Case.Sensitive);
        Encoding.UTF8.GetString(database.ReadAllBytes()).ShouldNotContain(Private, Case.Sensitive);
    }

    [Fact]
    public async Task A_blocked_value_on_the_streaming_branch_is_an_error_event_and_no_model_call()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        using var response = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { Message = "hi", Parameters = Customer(BlockedValue) },
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        body.ShouldContain($"\"type\":\"{TraconErrorTypes.ContentBlocked}\"", Case.Sensitive);
        body.ShouldNotContain(Private, Case.Sensitive);
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_masked_value_reaches_the_model_and_the_record_masked()
    {
        using var database = new TempSqliteDatabase("parameter-guard-mask");
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, guard, database);

        using var response = await PostAsync(host, $"card {ScriptedContentGuard.MaskedTerm}");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().Instructions
            .ShouldBe($"Greet card {ScriptedContentGuard.Mask}.");

        guard.Readings
            .Where(static reading => reading.Text.Contains(ScriptedContentGuard.MaskedTerm, StringComparison.Ordinal))
            .Select(static reading => (reading.Source, reading.AgentName))
            .ShouldBe([(ContentGuardSource.UserMessage, AgentName)]);

        var run = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        (await EventsAsync(host, run.Id)).Select(static runEvent => runEvent.Type).ShouldContain(RunEventType.ContentMasked);
        (await RecordedAsync(host, run.Id)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("customer", $"card {ScriptedContentGuard.Mask}");
        Encoding.UTF8.GetString(database.ReadAllBytes()).ShouldNotContain(ScriptedContentGuard.MaskedTerm, Case.Sensitive);
    }

    [Fact]
    public async Task The_schemas_default_is_the_authors_text_and_is_not_read()
    {
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, guard, stored: true);

        // Both defaults hold the blocked term; a caller that repeats one of them sends the author's own text.
        using var bare = await PostAsync(host, customer: null);
        bare.StatusCode.ShouldBe(HttpStatusCode.OK, await bare.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using var repeated = await PostAsync(host, "friend", policy: DefaultPolicy);
        repeated.StatusCode.ShouldBe(HttpStatusCode.OK, await repeated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var runId = (await TraconTestHost.ReadJsonAsync(repeated)).GetProperty("runId").GetGuid();
        using var replay = await ReplayAsync(host, runId, parameters: null, stored: true);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        guard.Readings.ShouldAllBe(static reading => !reading.Text.Contains(ScriptedContentGuard.BlockedTerm, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_guard_that_throws_fails_the_run_before_the_model_and_records_no_value()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        using var response = await PostAsync(host, $"{ScriptedContentGuard.ExplodingTerm} {Private}");

        response.IsSuccessStatusCode.ShouldBeFalse();
        model.Requests.ShouldBeEmpty();

        var run = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);

        // Nothing is known about a value no guard finished reading, so none is recorded and a replay refuses.
        (await RecordedAsync(host, run.Id)).ShouldNotBeNull().Parameters.ShouldBeNull();
        host.Logs.AllText.ShouldNotContain(Private, Case.Sensitive);
    }

    [Fact]
    public async Task With_input_inspection_off_the_value_is_bound_unread()
    {
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(
            model,
            guard,
            configureServices: static services => services.Configure<TraconContentGuardOptions>(static options => options.InspectInput = false));

        using var response = await PostAsync(host, BlockedValue);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().Instructions.ShouldBe($"Greet {BlockedValue}.");
        guard.Readings.ShouldAllBe(static reading => !reading.Text.Contains(Private, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_oversized_value_is_refused_by_its_length_before_a_guard_reads_it()
    {
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(
            model,
            guard,
            configureServices: static services => services.Configure<TraconOptions>(static options => options.MaxParameterValueLength = 8));

        using var response = await PostAsync(host, BlockedValue);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        guard.Readings.ShouldBeEmpty();
        model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_queued_run_is_guarded()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        var blocked = await QueueAsync(host, BlockedValue);
        var masked = await QueueAsync(host, $"card {ScriptedContentGuard.MaskedTerm}");

        var refused = await host.WaitForTerminalRunAsync(blocked);
        refused.Status.ShouldBe(RunStatus.Failed);
        refused.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
        (await host.WaitForTerminalRunAsync(masked)).Status.ShouldBe(RunStatus.Completed);

        model.Requests.Select(static request => request.Options!.Instructions)
            .ShouldBe([$"Greet card {ScriptedContentGuard.Mask}."]);
        (await RecordedAsync(host, masked)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("customer", $"card {ScriptedContentGuard.Mask}");
    }

    [Fact]
    public async Task A_batch_item_is_guarded_on_its_own()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        using (var saved = await host.Client.PutAsJsonAsync(
                   "/tracon/api/schedules/guarded-batch",
                   new JobScheduleSaveRequest
                   {
                       HandlerKey = JobHandlerKeys.AgentBatch,
                       TargetName = AgentName,
                       Payload = JsonDocument.Parse(JsonSerializer.Serialize(new object[]
                       {
                           new { message = "one", parameters = new { customer = BlockedValue } },
                           new { message = "two", parameters = new { customer = $"card {ScriptedContentGuard.MaskedTerm}" } },
                       })).RootElement,
                   }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using var triggered = await host.Client.PostAsJsonAsync("/tracon/api/schedules/guarded-batch/trigger", new { });
        triggered.StatusCode.ShouldBe(HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var jobId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();
        var jobs = host.Services.GetRequiredService<IJobStore>();
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;

        await WaitUntil.ValueAsync(
            async () => (await jobs.GetAsync(tenant, jobId))!,
            static job => job.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled,
            "the batch job to finish");

        var items = (await jobs.ListItemsAsync(jobId)).OrderBy(static item => item.Seq).ToList();

        items.Select(static item => item.Status).ShouldBe([JobItemStatus.Failed, JobItemStatus.Completed]);
        items[0].Error.ShouldNotBeNull().ShouldNotContain(Private, Case.Sensitive);
        model.Requests.Select(static request => request.Options!.Instructions)
            .ShouldBe([$"Greet card {ScriptedContentGuard.Mask}."]);
        (await RecordedAsync(host, items[1].RunId!.Value)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("customer", $"card {ScriptedContentGuard.Mask}");
    }

    [Fact]
    public async Task An_evaluation_case_is_guarded()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        using (var suite = await host.Client.PutAsJsonAsync(
                   "/tracon/api/evals/guarded-suite",
                   new EvalSuiteSaveRequest
                   {
                       AgentName = AgentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   }))
        {
            suite.EnsureSuccessStatusCode();
        }

        using (var cases = await host.Client.PutAsJsonAsync(
                   "/tracon/api/evals/guarded-suite/cases",
                   new object[]
                   {
                       new { query = "blocked", parameters = new { customer = BlockedValue } },
                       new { query = "masked", parameters = new { customer = $"card {ScriptedContentGuard.MaskedTerm}" } },
                   }))
        {
            cases.EnsureSuccessStatusCode();
        }

        using var triggered = await host.Client.PostAsJsonAsync("/tracon/api/evals/guarded-suite/run", new { });
        var evalRunId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();

        var detail = await WaitUntil.ValueAsync(
            async () =>
            {
                using var response = await host.Client.GetAsync($"/tracon/api/evals/runs/{evalRunId}");

                return await TraconTestHost.ReadJsonAsync(response);
            },
            static body => body.GetProperty("run").GetProperty("status").GetString() is "Completed" or "Failed",
            "the eval run to finish");

        var results = detail.GetProperty("results").EnumerateArray().ToList();
        results.Count.ShouldBe(2);
        var passed = results.Where(static result => result.GetProperty("passed").GetBoolean()).ToList();
        var maskedRun = passed.ShouldHaveSingleItem().GetProperty("runId").GetGuid();
        results.ShouldAllBe(static result => !result.ToString().Contains(Private, StringComparison.Ordinal));
        model.Requests.Select(static request => request.Options!.Instructions)
            .ShouldBe([$"Greet card {ScriptedContentGuard.Mask}."]);
        (await RecordedAsync(host, maskedRun)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("customer", $"card {ScriptedContentGuard.Mask}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replay_that_overrides_a_value_is_guarded(bool stored)
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard(), stored: stored);

        using var source = await PostAsync(host, "Acme");
        source.StatusCode.ShouldBe(HttpStatusCode.OK);
        var sourceId = (await TraconTestHost.ReadJsonAsync(source)).GetProperty("runId").GetGuid();
        var calls = model.Requests.Count;

        using var replay = await ReplayAsync(host, sourceId, Customer(BlockedValue), stored);

        var body = await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        replay.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, body);
        body.ShouldNotContain(Private, Case.Sensitive);
        model.Requests.Count.ShouldBe(calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replay_reads_the_recorded_value_again(bool stored)
    {
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, guard, stored: stored);

        using var source = await PostAsync(host, "Acme");
        var sourceId = (await TraconTestHost.ReadJsonAsync(source)).GetProperty("runId").GetGuid();
        var calls = model.Requests.Count;

        // The guard learnt something since the source run.
        guard.AlsoBlocked = "Acme";

        using var replay = await ReplayAsync(host, sourceId, parameters: null, stored);

        replay.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task An_approval_resume_reads_the_recorded_value_again()
    {
        const string SessionId = "guarded-approval";
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("cancel_order", new { orderId = "ORD-7" })
            .EchoesLastToolResult();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, guard, toolNames: ["cancel_order"]);

        var sourceId = await QueueAsync(host, "Acme", SessionId);
        await host.WaitForRunStatusAsync(sourceId, "AwaitingApproval");
        var calls = model.Requests.Count;

        guard.AlsoBlocked = "Acme";

        using var pending = await host.Client.GetAsync("/tracon/api/approvals/pending");
        var approvalId = (await TraconTestHost.ReadJsonAsync(pending)).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid();

        using var decided = await host.Client.PostAsJsonAsync(
            $"/tracon/api/approvals/{approvalId}/decide",
            new ApprovalDecisionRequest { Approved = true });
        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var resumed = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId, OnlyRootRuns = false }))
                .FirstOrDefault(record => record.Id != sourceId),
            static record => record is { Status: RunStatus.Completed or RunStatus.Failed },
            "the resumed run to settle");

        resumed!.Status.ShouldBe(RunStatus.Failed);
        resumed.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
        model.Requests.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task A_blocked_workflow_value_fails_the_root_run_before_any_step_and_is_kept_nowhere()
    {
        using var database = new TempSqliteDatabase("workflow-guard-block");
        var provider = WorkflowParameterBindingTests.Provider();
        var guard = new ScriptedContentGuard();
        await using var host = await WorkflowParameterBindingTests.StartAsync(
            provider,
            builder => builder.AddContentGuard(guard).UseSqlite(database.ConnectionString));
        await WorkflowParameterBindingTests.SaveWorkflowAsync(host);

        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/workflows/podcast/run",
            new WorkflowRunHttpRequest { Message = "Episode 12", Parameters = WorkflowParameterBindingTests.Values(("tone", BlockedValue)) },
            TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var frames = (await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken))).ToList();

        // The same last frame a blocked agent run streams, and no 'done' after it.
        var last = frames[^1];
        last.Event.ShouldBe("error");
        var error = JsonDocument.Parse(last.Data).RootElement;
        error.GetProperty("type").GetString().ShouldBe(TraconErrorTypes.ContentBlocked);
        error.GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("blocked-term", Case.Sensitive);
        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "done", StringComparison.Ordinal));
        frames.ShouldAllBe(static frame => !frame.Data.Contains(Private, StringComparison.Ordinal));

        var runs = await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { Take = 50, OnlyRootRuns = false });
        var root = runs.ShouldHaveSingleItem();
        root.Status.ShouldBe(RunStatus.Failed);
        root.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
        root.Error.Message.ShouldNotContain(Private, Case.Sensitive);
        provider.Requests.ShouldBeEmpty();

        var events = await EventsAsync(host, root.Id);
        events.Select(static runEvent => runEvent.Type).ShouldContain(RunEventType.ContentBlocked);
        events.ShouldAllBe(static runEvent => !$"{runEvent.Text}{runEvent.Payload}".Contains(Private, StringComparison.Ordinal));

        var input = await host.Client.GetStringAsync(new Uri($"/tracon/api/runs/{root.Id}/input", UriKind.Relative), TestContext.Current.CancellationToken);
        input.ShouldNotContain(Private, Case.Sensitive);
        (await RecordedAsync(host, root.Id)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("tone", "[content_blocked]");

        var audit = await host.Client.GetStringAsync(new Uri("/tracon/api/audit?action=content.blocked", UriKind.Relative), TestContext.Current.CancellationToken);
        audit.ShouldContain($"run:{root.Id}", Case.Sensitive);
        audit.ShouldNotContain(Private, Case.Sensitive);
        host.Logs.AllText.ShouldNotContain(Private, Case.Sensitive);
        Encoding.UTF8.GetString(database.ReadAllBytes()).ShouldNotContain(Private, Case.Sensitive);
    }

    [Fact]
    public async Task A_masked_workflow_value_is_recorded_and_reaches_the_steps_masked()
    {
        using var database = new TempSqliteDatabase("workflow-guard-mask");
        var provider = WorkflowParameterBindingTests.Provider();
        await using var host = await WorkflowParameterBindingTests.StartAsync(
            provider,
            builder => builder.AddContentGuard(new ScriptedContentGuard()).UseSqlite(database.ConnectionString));
        await WorkflowParameterBindingTests.SaveWorkflowAsync(host);

        var run = await WorkflowParameterBindingTests.RunAsync(host, "podcast", new WorkflowRunHttpRequest
        {
            Message = "Episode 12",
            Parameters = WorkflowParameterBindingTests.Values(("tone", $"card {ScriptedContentGuard.MaskedTerm}")),
        });

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        provider.Requests.ShouldNotBeEmpty();
        provider.Requests.ShouldAllBe(static request => !request.Options!.Instructions!.Contains(ScriptedContentGuard.MaskedTerm, StringComparison.Ordinal));
        (await EventsAsync(host, run.Id)).Select(static runEvent => runEvent.Type).ShouldContain(RunEventType.ContentMasked);

        var runs = await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { Take = 50, OnlyRootRuns = false });
        runs.Count.ShouldBe(3);

        foreach (var candidate in runs)
        {
            (await RecordedAsync(host, candidate.Id)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
                .ShouldContainKeyAndValue("tone", $"card {ScriptedContentGuard.Mask}");
        }

        Encoding.UTF8.GetString(database.ReadAllBytes()).ShouldNotContain(ScriptedContentGuard.MaskedTerm, Case.Sensitive);
    }

    [Fact]
    public async Task A_queued_workflow_run_is_guarded()
    {
        var provider = WorkflowParameterBindingTests.Provider();
        await using var host = await WorkflowParameterBindingTests.StartAsync(
            provider,
            builder => builder.AddContentGuard(new ScriptedContentGuard()));
        await WorkflowParameterBindingTests.SaveWorkflowAsync(host);

        var blocked = await QueueWorkflowAsync(host, BlockedValue);
        var refused = await host.WaitForTerminalRunAsync(blocked);
        refused.Status.ShouldBe(RunStatus.Failed);
        refused.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
        provider.Requests.ShouldBeEmpty();
        (await RecordedAsync(host, blocked)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("tone", "[content_blocked]");

        var masked = await QueueWorkflowAsync(host, $"card {ScriptedContentGuard.MaskedTerm}");
        (await host.WaitForTerminalRunAsync(masked)).Status.ShouldBe(RunStatus.Completed);
        (await RecordedAsync(host, masked)).ShouldNotBeNull().Parameters.ShouldNotBeNull()
            .ShouldContainKeyAndValue("tone", $"card {ScriptedContentGuard.Mask}");
    }

    /// <summary>A step reads the value again for its own agent, so a rule about that agent still applies to it.</summary>
    [Fact]
    public async Task A_workflow_step_is_guarded_for_its_own_agent()
    {
        var provider = WorkflowParameterBindingTests.Provider();
        var guard = new ScriptedContentGuard { AlsoBlocked = "quiet", OnlyAgent = "writer" };
        await using var host = await WorkflowParameterBindingTests.StartAsync(provider, builder => builder.AddContentGuard(guard));
        await WorkflowParameterBindingTests.SaveWorkflowAsync(host);

        var run = await WorkflowParameterBindingTests.RunAsync(host, "podcast", new WorkflowRunHttpRequest
        {
            Message = "Episode 12",
            Parameters = WorkflowParameterBindingTests.Values(("tone", "quiet")),
        });

        run.Status.ShouldBe(RunStatus.Failed);
        provider.Requests.ShouldBeEmpty();

        var steps = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { Take = 50, OnlyRootRuns = false }))
            .Where(candidate => candidate.ParentRunId == run.Id)
            .ToList();

        steps.ShouldHaveSingleItem().Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
    }

    [Fact]
    public async Task An_agent_resolved_in_code_with_values_is_guarded()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();

        var blocked = (await catalog.ResolveAsync(AgentName, new AgentResolveOptions { Parameters = Customer(BlockedValue) }, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();
        var masked = (await catalog.ResolveAsync(AgentName, new AgentResolveOptions { Parameters = Customer(ScriptedContentGuard.MaskedTerm) }, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

        var refusal = await Should.ThrowAsync<TraconContentBlockedException>(async () => await blocked.RunAsync("hi"));
        refusal.Message.ShouldNotContain(Private, Case.Sensitive);
        await masked.RunAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        model.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().Instructions.ShouldBe($"Greet {ScriptedContentGuard.Mask}.");
    }

    /// <summary>The compiler's own method applies no decorator, so nothing but the agent it returns can refuse.</summary>
    [Fact]
    public async Task An_agent_the_compiler_binds_refuses_to_run_without_any_wrapper()
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard());

        var agent = await host.Services.GetRequiredService<AgentDefinitionCompiler>()
            .CompileParameterizedAsync(Definition(), culture: null, Customer(BlockedValue), TestContext.Current.CancellationToken);

        await Should.ThrowAsync<TraconContentBlockedException>(async () => await agent.RunAsync("hi"));

        await Should.ThrowAsync<TraconContentBlockedException>(async () =>
        {
            await foreach (var _ in agent.RunStreamingAsync("hi"))
            {
            }
        });

        model.Requests.ShouldBeEmpty();
    }

    /// <summary>A bound agent is never cached, so one tenant's verdict cannot travel to another's run.</summary>
    [Fact]
    public async Task One_tenants_verdict_does_not_reach_another_tenant_that_sends_the_same_value()
    {
        var model = NewModel();
        var guard = new ScriptedContentGuard { AlsoBlocked = "shared-value", OnlyTenant = "tenant-a" };
        await using var host = await StartAsync(model, guard);
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();

        async Task<bool> IsRefusedAsync(string tenant)
        {
            using var scope = AmbientTenantScope.Begin(tenant);

            var agent = (await catalog.ResolveAsync(AgentName, new AgentResolveOptions { Parameters = Customer("shared-value") }))
                .ShouldNotBeNull();

            try
            {
                await agent.RunAsync("hi");

                return false;
            }
            catch (TraconContentBlockedException)
            {
                return true;
            }
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(index => IsRefusedAsync(index % 2 == 0 ? "tenant-a" : "tenant-b")));

        outcomes.ShouldBe([.. Enumerable.Range(0, 20).Select(static index => index % 2 == 0)]);
        model.Requests.Count.ShouldBe(10);
    }

    /// <summary>The limit is for what a caller sends. A mask can be longer than the text it hides, and so can the author's default.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_value_its_mask_made_longer_than_the_limit_is_replayed(bool stored)
    {
        var model = NewModel();
        await using var host = await StartAsync(model, new ScriptedContentGuard { AlsoMasked = "ab" }, configureServices: ShortValues, stored: stored);

        using var source = await PostAsync(host, "ab");
        source.StatusCode.ShouldBe(HttpStatusCode.OK, await source.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sourceId = (await TraconTestHost.ReadJsonAsync(source)).GetProperty("runId").GetGuid();

        using var replay = await ReplayAsync(host, sourceId, parameters: null, stored);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests[^1].Options!.Instructions.ShouldBe($"Greet {ScriptedContentGuard.Mask}.");

        // What the replay's caller sends is still measured.
        using var tooLong = await ReplayAsync(host, sourceId, Customer("abcde"), stored);
        tooLong.IsSuccessStatusCode.ShouldBeFalse();
        (await tooLong.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldContain("customer");
        model.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_value_its_mask_made_longer_than_the_limit_survives_an_approval()
    {
        const string SessionId = "masked-approval";
        var model = new FakeModelProvider(ProviderName)
            .CallsTool("cancel_order", new { orderId = "ORD-7" })
            .EchoesLastToolResult();
        await using var host = await StartAsync(model, new ScriptedContentGuard { AlsoMasked = "ab" }, toolNames: ["cancel_order"], configureServices: ShortValues);

        var sourceId = await QueueAsync(host, "ab", SessionId);
        await host.WaitForRunStatusAsync(sourceId, "AwaitingApproval");

        using var pending = await host.Client.GetAsync("/tracon/api/approvals/pending");
        var approvalId = (await TraconTestHost.ReadJsonAsync(pending)).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid();
        using var decided = await host.Client.PostAsJsonAsync($"/tracon/api/approvals/{approvalId}/decide", new ApprovalDecisionRequest { Approved = true });
        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var resumed = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId, OnlyRootRuns = false }))
                .FirstOrDefault(record => record.Id != sourceId),
            static record => record is { Status: RunStatus.Completed or RunStatus.Failed },
            "the resumed run to settle");

        resumed!.Status.ShouldBe(RunStatus.Completed, resumed.Error?.Message);
        model.Requests[^1].Options!.Instructions.ShouldBe($"Greet {ScriptedContentGuard.Mask}.");
    }

    [Fact]
    public async Task A_workflow_value_its_mask_made_longer_than_the_limit_reaches_the_steps_and_a_resume()
    {
        var provider = WorkflowParameterBindingTests.Provider();
        await using var host = await WorkflowParameterBindingTests.StartAsync(provider, builder =>
        {
            builder.AddContentGuard(new ScriptedContentGuard { AlsoMasked = "ab" });
            ShortValues(builder.Services);
        });
        await WorkflowParameterBindingTests.SaveWorkflowAsync(host);

        var run = await WorkflowParameterBindingTests.RunAsync(host, "podcast", new WorkflowRunHttpRequest
        {
            Message = "Episode 12",
            Parameters = WorkflowParameterBindingTests.Values(("tone", "ab")),
        });

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        provider.Requests.ShouldNotBeEmpty();
        provider.Requests.ShouldAllBe(static request => request.Options!.Instructions!.Contains(ScriptedContentGuard.Mask, StringComparison.Ordinal));

        using var resume = await host.Client.PostAsync(new Uri($"/tracon/api/workflows/runs/{run.Id}/resume", UriKind.Relative), null);
        var frames = await SseReader.ReadAllAsync(await resume.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

        frames[^1].Event.ShouldBe("done", frames[^1].Data);
    }

    private static void ShortValues(IServiceCollection services)
        => services.Configure<TraconOptions>(static options => options.MaxParameterValueLength = 4);

    private const string DefaultPolicy = $"Never repeat the {ScriptedContentGuard.BlockedTerm}.";

    private static readonly Uri RunUri = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    private static AgentDefinition Definition(IReadOnlyList<string>? toolNames = null) => new()
    {
        Name = AgentName,
        Instructions = "Greet {{customer}}.",
        Parameters =
        [
            new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, DefaultValue = "friend" },
            new AgentParameter { Name = "policy", Kind = AgentParameterKind.Text, DefaultValue = DefaultPolicy },
        ],
        Model = new ModelBinding { Provider = ProviderName, Model = Model },
        ToolNames = toolNames ?? [],
        Origin = AgentDefinitionOrigin.Code,
    };

    private static FakeModelProvider NewModel()
        => new FakeModelProvider(ProviderName).EchoesUserMessage();

    private static Dictionary<string, string> Customer(string value)
        => new(StringComparer.Ordinal) { ["customer"] = value };

    private static async Task<TraconTestHost> StartAsync(
        FakeModelProvider model,
        ScriptedContentGuard guard,
        TempSqliteDatabase? database = null,
        IReadOnlyList<string>? toolNames = null,
        Action<IServiceCollection>? configureServices = null,
        bool stored = false)
    {
        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(model);
                builder.AddContentGuard(guard);
                builder.AddTool(
                    (Func<string, string>)(static orderId => $"{orderId} canceled."),
                    name: "cancel_order",
                    description: "Cancels an order.",
                    configure: static options => options.RequiresApproval = true);
                if (!stored)
                {
                    builder.AddAgent(Definition(toolNames));
                }

                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));

                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }
            },
            configureServices: configureServices);

        if (stored)
        {
            var definition = Definition(toolNames);

            using var created = await host.Client.PostAsJsonAsync(
                new Uri("/tracon/api/agents", UriKind.Relative),
                new AgentDefinitionRequest
                {
                    Name = definition.Name,
                    Instructions = definition.Instructions,
                    Parameters = definition.Parameters,
                    Model = definition.Model,
                    ToolNames = definition.ToolNames,
                },
                TestContext.Current.CancellationToken);
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        return host;
    }

    private static async Task<HttpResponseMessage> PostAsync(TraconTestHost host, string? customer, string? policy = null)
    {
        var parameters = customer is null ? null : Customer(customer);

        if (policy is not null)
        {
            parameters!["policy"] = policy;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hi", Parameters = parameters }),
        };

        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<Guid> QueueAsync(TraconTestHost host, string customer, string? sessionId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "cancel the order", SessionId = sessionId, Parameters = Customer(customer) }),
        };

        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    // A definition registered in code cannot be recompiled, so it replays with its live tools (it has none here).
    private static async Task<Guid> QueueWorkflowAsync(TraconTestHost host, string tone)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/workflows/podcast/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new WorkflowRunHttpRequest { Message = "Episode 12", Parameters = WorkflowParameterBindingTests.Values(("tone", tone)) }),
        };

        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private static Task<HttpResponseMessage> ReplayAsync(
        TraconTestHost host,
        Guid runId,
        IReadOnlyDictionary<string, string>? parameters,
        bool stored)
        => host.Client.PostAsJsonAsync(
            $"/tracon/api/runs/{runId}/replay",
            new { toolMode = stored ? "NoTools" : "LiveTools", parameters },
            TestContext.Current.CancellationToken);

    private static async Task<List<RunEvent>> EventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services.GetRequiredService<IRunStore>()
                           .ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static async Task<RunInputRecord?> RecordedAsync(TraconTestHost host, Guid runId)
        => await host.Services.GetRequiredService<IRunInputStore>()
            .GetAsync(host.Services.GetRequiredService<ITenantContext>().TenantId, runId, TestContext.Current.CancellationToken);
}
