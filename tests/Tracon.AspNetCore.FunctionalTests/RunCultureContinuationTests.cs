using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A run records the culture it was requested with, and every run Tracon starts from it runs on that culture: the
/// continuation after an approval decision, an automatic continuation after a crash, and a replay.
/// </summary>
/// <remarks>
/// The claim is about the text the model receives, so it is read from <see cref="FakeModelProvider.Requests"/>. A
/// crashed run cannot be produced in process; it is seeded as <c>RunContinuationTests</c> seeds one, and the queue, the
/// worker and the compiled agent run for real.
/// </remarks>
public sealed class RunCultureContinuationTests
{
    private const string AgentName = "cultured-agent";
    private const string ModelName = "cultured-model";
    private const string Instructions = "Give a short answer.";
    private const string TurkishInstructions = "Give a short answer in the tr text.";
    private const string ParameterInstructions = "Serve {{customer}}.";
    private const string TurkishParameterInstructions = "Serve {{customer}} in the tr text.";
    private const string SessionId = "culture-session";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approval_resume_keeps_the_culture_the_run_was_requested_with(bool recordRunInput)
    {
        var provider = ApprovalProvider();
        await using var host = await StartApprovalHostAsync(provider, recordRunInput);
        await CreateAgentAsync(host, parameterized: false, tools: ["cancel_order"]);

        var sourceRunId = await QueueRunAsync(host, "tr");
        await host.WaitForRunStatusAsync(sourceRunId, "AwaitingApproval");

        LastInstructions(provider).ShouldBe(TurkishInstructions);

        var resumed = await DecideAndWaitAsync(host, [sourceRunId]);

        resumed.Status.ShouldBe(RunStatus.Completed, resumed.Error?.Message);
        LastInstructions(provider).ShouldBe(TurkishInstructions);
        resumed.Culture.ShouldBe("tr");
        (await RunAsync(host, sourceRunId)).Culture.ShouldBe("tr");
    }

    [Fact]
    public async Task A_resumed_run_that_asks_again_is_resumed_in_the_same_culture_again()
    {
        var provider = new FakeModelProvider("culture-provider")
            .CallsTool("cancel_order", new { orderId = "ORD-7" })
            .CallsTool("cancel_order", new { orderId = "ORD-8" })
            .EchoesLastToolResult();
        await using var host = await StartApprovalHostAsync(provider, recordRunInput: true);
        await CreateAgentAsync(host, parameterized: false, tools: ["cancel_order"]);

        var sourceRunId = await QueueRunAsync(host, "tr");
        await host.WaitForRunStatusAsync(sourceRunId, "AwaitingApproval");

        var first = await DecideAndWaitAsync(host, [sourceRunId]);

        first.Status.ShouldBe(RunStatus.AwaitingApproval, first.Error?.Message);

        var second = await DecideAndWaitAsync(host, [sourceRunId, first.Id]);

        second.Status.ShouldBe(RunStatus.Completed, second.Error?.Message);
        second.Culture.ShouldBe("tr");
        provider.Requests.ShouldAllBe(static request => request.Options!.Instructions == TurkishInstructions);
    }

    [Fact]
    public async Task An_approval_resume_of_a_parameterized_agent_keeps_the_culture_and_the_values()
    {
        var provider = ApprovalProvider();
        await using var host = await StartApprovalHostAsync(provider, recordRunInput: true);
        await CreateAgentAsync(host, parameterized: true, tools: ["cancel_order"]);

        var sourceRunId = await QueueRunAsync(host, "tr", customer: "Acme");
        await host.WaitForRunStatusAsync(sourceRunId, "AwaitingApproval");

        var resumed = await DecideAndWaitAsync(host, [sourceRunId]);

        resumed.Status.ShouldBe(RunStatus.Completed, resumed.Error?.Message);
        LastInstructions(provider).ShouldBe("Serve Acme in the tr text.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_crash_continuation_uses_the_interrupted_runs_culture(bool parameterized)
    {
        var provider = EchoProvider();
        await using var host = await StartReconcilingHostAsync(provider);
        await CreateAgentAsync(host, parameterized, tools: []);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var sourceRunId = await SeedCrashedRunAsync(host, parameterized ? "Acme" : null);

        var continuation = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                .FirstOrDefault(record => record.Id != sourceRunId),
            static record => record is { Status: RunStatus.Completed or RunStatus.Failed },
            "the continuation of the interrupted run to settle");

        continuation.ShouldNotBeNull().Status.ShouldBe(RunStatus.Completed, continuation!.Error?.Message);
        LastInstructions(provider).ShouldBe(parameterized ? "Serve Acme in the tr text." : TurkishInstructions);
        continuation.Culture.ShouldBe("tr");
    }

    [Fact]
    public async Task The_queued_row_of_an_approval_decision_holds_the_source_runs_culture()
    {
        // No worker: the row is the one the decision request wrote.
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        var runs = host.Services.GetRequiredService<IRunStore>();
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var sourceRunId = TraconId.NewId();
        var approvalId = Guid.NewGuid();

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = sourceRunId,
            AgentName = AgentName,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = tenant,
            SessionId = SessionId,
            Culture = "tr",
        });
        await host.Services.GetRequiredService<IPendingApprovalStore>().CreateAsync(new PendingApproval
        {
            Id = approvalId,
            TenantId = tenant,
            RunId = sourceRunId,
            SessionId = SessionId,
            RequestId = "request-1",
            ToolName = "cancel_order",
            Status = ApprovalStatus.Pending,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        using var decided = await host.Client.PostAsJsonAsync(
            $"/tracon/api/approvals/{approvalId}/decide",
            new ApprovalDecisionRequest { Approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        var resume = (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
            .Single(record => record.Id != sourceRunId);

        resume.Status.ShouldBe(RunStatus.Queued);
        resume.Culture.ShouldBe("tr");
    }

    [Fact]
    public async Task The_queued_row_of_a_crash_continuation_holds_the_source_runs_culture()
    {
        // No worker: the row is the one the reconciler wrote before it queued the job.
        var provider = EchoProvider();
        await using var host = await StartReconcilingHostAsync(provider, worker: false);
        await CreateAgentAsync(host, parameterized: false, tools: []);
        var runs = host.Services.GetRequiredService<IRunStore>();
        var sourceRunId = await SeedCrashedRunAsync(host, customer: null);

        var continuation = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                .FirstOrDefault(record => record.Id != sourceRunId),
            static record => record is not null,
            "the queued row of the continuation");

        continuation.ShouldNotBeNull().Status.ShouldBe(RunStatus.Queued);
        continuation!.Culture.ShouldBe("tr");
        continuation.ContinuedFromRunId.ShouldBe(sourceRunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replay_uses_the_source_runs_culture(bool parameterized)
    {
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized, tools: []);

        var sourceRunId = await RunOnceAsync(host, provider, "tr", parameterized ? "Acme" : null);
        var replayRunId = await ReplayAsync(host, sourceRunId);

        LastInstructions(provider).ShouldBe(parameterized ? "Serve Acme in the tr text." : TurkishInstructions);
        (await RunAsync(host, replayRunId)).Culture.ShouldBe("tr");
    }

    [Fact]
    public async Task A_culture_whose_entry_is_gone_replays_on_the_default_instructions()
    {
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized: false, tools: []);

        var sourceRunId = await RunOnceAsync(host, provider, "tr", customer: null);

        using var updated = await host.Client.PutAsJsonAsync(
            $"/tracon/api/agents/{AgentName}",
            new AgentDefinitionRequest
            {
                Name = AgentName,
                Instructions = Instructions,
                Model = new ModelBinding { Provider = "culture-provider", Model = ModelName },
            });
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());

        var replayRunId = await ReplayAsync(host, sourceRunId);

        LastInstructions(provider).ShouldBe(Instructions);

        var replay = await RunAsync(host, replayRunId);
        replay.Status.ShouldBe(RunStatus.Completed);
        replay.Culture.ShouldBe("tr", "the record holds the requested text, not the entry it selected");
    }

    [Fact]
    public async Task A_run_reads_back_its_culture_and_a_run_without_one_reads_null()
    {
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized: false, tools: []);

        var withCulture = await RunOnceAsync(host, provider, "tr-TR", customer: null);
        var without = await RunOnceAsync(host, provider, culture: null, customer: null);

        using var first = await host.Client.GetAsync($"/tracon/api/runs/{withCulture}");
        using var second = await host.Client.GetAsync($"/tracon/api/runs/{without}");

        (await TraconTestHost.ReadJsonAsync(first)).GetProperty("culture").GetString().ShouldBe("tr-TR");
        (await TraconTestHost.ReadJsonAsync(second)).GetProperty("culture").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_queued_run_holds_its_culture_before_a_worker_takes_it()
    {
        // No worker: the row is the one the request wrote.
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized: false, tools: []);

        var runId = await QueueRunAsync(host, "tr");

        var row = await RunAsync(host, runId);
        row.Status.ShouldBe(RunStatus.Queued);
        row.Culture.ShouldBe("tr");
        provider.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sub_agent_run_records_the_culture_it_inherited()
    {
        var provider = new FakeModelProvider("culture-provider")
            .CallsTool("helper", new { query = "sub task" })
            .RespondsWith("sub task done")
            .EchoesLastToolResult();
        await using var host = await StartHostAsync(provider);

        await CreateAsync(host, new AgentDefinitionRequest
        {
            Name = "helper",
            Instructions = Instructions,
            InstructionsByCulture = new Dictionary<string, string>(StringComparer.Ordinal) { ["tr"] = TurkishInstructions },
            Model = new ModelBinding { Provider = "culture-provider", Model = ModelName },
        });
        await CreateAsync(host, new AgentDefinitionRequest
        {
            Name = AgentName,
            Instructions = "Delegate.",
            Model = new ModelBinding { Provider = "culture-provider", Model = ModelName },
            CallableAgents = [new CallableAgentReference { Name = "helper" }],
            SubAgents = new SubAgentSettings { CallMode = SubAgentCallMode.Tool },
        });

        var rootId = await RunOnceAsync(host, provider, "tr", customer: null);

        var child = (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery { RootRunId = rootId, OnlyRootRuns = false }))
            .Single(run => run.Id != rootId);

        child.Culture.ShouldBe("tr");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_culture_longer_than_the_record_holds_is_refused_at_the_input(bool queued)
    {
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized: false, tools: []);

        using var request = RunRequest(new AgentRunRequest { Message = "hi", Culture = new string('t', 86) }, queued);
        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).ShouldContain("culture", Case.Insensitive);
        provider.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_culture_of_the_longest_stored_length_is_accepted()
    {
        var provider = EchoProvider();
        await using var host = await StartHostAsync(provider);
        await CreateAgentAsync(host, parameterized: false, tools: []);
        var culture = "tr-" + new string('x', 82);

        var runId = await RunOnceAsync(host, provider, culture, customer: null);

        (await RunAsync(host, runId)).Culture.ShouldBe(culture);
    }

    [Fact]
    public async Task A_queued_job_with_a_culture_too_long_to_store_runs_and_records_none()
    {
        // A job payload written by hand (a schedule, the embedding code) does not pass the HTTP input.
        var provider = EchoProvider();
        await using var host = await StartHostAsync(
            provider,
            static builder => builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20)));
        await CreateAgentAsync(host, parameterized: false, tools: []);

        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var runId = TraconId.NewId();

        await host.Services.GetRequiredService<IJobStore>().EnqueueAsync(
            new JobRecord
            {
                Id = runId,
                TenantId = tenant,
                HandlerKey = JobHandlerKeys.AgentRun,
                TargetName = AgentName,
                Status = JobStatus.Pending,
                Payload = JsonSerializer.SerializeToElement(new
                {
                    runId = runId.ToString(),
                    message = "hi",
                    culture = "tr-" + new string('x', 90),
                }),
                ScheduledFor = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            [],
            TestContext.Current.CancellationToken);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = await WaitUntil.ValueAsync(
            async () => await runs.GetRunAsync(runId),
            static record => record is { Status: RunStatus.Completed or RunStatus.Failed },
            "the hand-written job's run to settle");

        run.ShouldNotBeNull().Status.ShouldBe(RunStatus.Completed, run!.Error?.Message);
        run.Culture.ShouldBeNull();
        host.Logs.AllText.ShouldContain("stores no culture");
    }

    private static FakeModelProvider EchoProvider()
        => new FakeModelProvider("culture-provider").EchoesUserMessage();

    private static FakeModelProvider ApprovalProvider()
        => new FakeModelProvider("culture-provider")
            .CallsTool("cancel_order", new { orderId = "ORD-7" })
            .EchoesLastToolResult();

    private static string? LastInstructions(FakeModelProvider provider)
        => provider.Requests[^1].Options!.Instructions;

    private static Task<TraconTestHost> StartHostAsync(
        FakeModelProvider provider,
        Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(builder =>
        {
            builder.AddModelProvider(provider);
            configure?.Invoke(builder);
        });

    private static Task<TraconTestHost> StartApprovalHostAsync(FakeModelProvider provider, bool recordRunInput)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder
                    .AddModelProvider(provider)
                    .AddTool(
                        (Func<string, string>)(orderId => $"{orderId} canceled."),
                        name: "cancel_order",
                        description: "Cancels an order.",
                        configure: static options => options.RequiresApproval = true);
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services =>
                services.Configure<TraconOptions>(options => options.RunRecording.RecordRunInput = recordRunInput));

    /// <summary>Seeds a run its process never finished: requested in <c>tr</c>, with a recorded input.</summary>
    private static async Task<Guid> SeedCrashedRunAsync(TraconTestHost host, string? customer)
    {
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;
        var runId = TraconId.NewId();

        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = AgentName,
            Status = RunStatus.Running,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            TenantId = tenant,
            SessionId = SessionId,
            Culture = "tr",
        });

        await host.Services.GetRequiredService<IRunInputStore>().SaveAsync(new RunInputRecord
        {
            RunId = runId,
            TenantId = tenant,
            Messages = [new ChatMessage(ChatRole.User, "where is the order")],
            Parameters = customer is null
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = customer },
            CreatedAt = DateTimeOffset.UtcNow,
        });

        return runId;
    }

    private static Task<TraconTestHost> StartReconcilingHostAsync(FakeModelProvider provider, bool worker = true)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);

                if (worker)
                {
                    builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
                }
            },
            configureServices: static services =>
            {
                services.Configure<RunReconciliationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.ScanInterval = TimeSpan.FromMilliseconds(30);
                    options.OrphanThreshold = TimeSpan.FromMinutes(5);
                    options.HeartbeatInterval = TimeSpan.FromSeconds(30);
                });
                services.Configure<TraconRunContinuationOptions>(static options =>
                {
                    options.Enabled = true;
                    options.MaxAttempts = 1;
                });
            });

    private static Task CreateAgentAsync(TraconTestHost host, bool parameterized, IReadOnlyList<string> tools)
        => CreateAsync(host, new AgentDefinitionRequest
        {
            Name = AgentName,
            Instructions = parameterized ? ParameterInstructions : Instructions,
            InstructionsByCulture = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tr"] = parameterized ? TurkishParameterInstructions : TurkishInstructions,
            },
            Parameters = parameterized
                ? [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, DefaultValue = "friend" }]
                : [],
            Model = new ModelBinding { Provider = "culture-provider", Model = ModelName },
            ToolNames = [.. tools],
        });

    private static async Task CreateAsync(TraconTestHost host, AgentDefinitionRequest definition)
    {
        using var created = await host.Client.PostAsJsonAsync("/tracon/api/agents", definition);
        created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync());
    }

    private static HttpRequestMessage RunRequest(AgentRunRequest body, bool queued)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{AgentName}/run")
        {
            Content = JsonContent.Create(body),
        };

        if (queued)
        {
            request.Headers.Add("Prefer", "respond-async");
        }

        return request;
    }

    private static async Task<Guid> QueueRunAsync(TraconTestHost host, string culture, string? customer = null)
    {
        using var request = RunRequest(
            new AgentRunRequest
            {
                Message = "cancel the order",
                SessionId = SessionId,
                Culture = culture,
                Parameters = customer is null
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = customer },
            },
            queued: true);

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    /// <summary>Runs the agent on the request's own thread and returns the id of the run it recorded.</summary>
    private static async Task<Guid> RunOnceAsync(
        TraconTestHost host,
        FakeModelProvider provider,
        string? culture,
        string? customer)
    {
        var before = provider.Requests.Count;

        using var request = RunRequest(
            new AgentRunRequest
            {
                Message = "hi",
                Culture = culture,
                Parameters = customer is null
                    ? null
                    : new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = customer },
            },
            queued: false);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await host.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        provider.Requests.Count.ShouldBeGreaterThan(before);

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();
    }

    private static async Task<Guid> ReplayAsync(TraconTestHost host, Guid sourceRunId)
    {
        using var response = await host.Client.PostAsJsonAsync($"/tracon/api/runs/{sourceRunId}/replay", new RunReplayRequest());

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("runId").GetGuid();
    }

    private static async Task<RunRecord> RunAsync(TraconTestHost host, Guid runId)
        => (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

    private static async Task<RunRecord> DecideAndWaitAsync(TraconTestHost host, IReadOnlyList<Guid> knownRuns)
    {
        using var pendingResponse = await host.Client.GetAsync("/tracon/api/approvals/pending");
        var approvalId = (await TraconTestHost.ReadJsonAsync(pendingResponse))
            .EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid();

        using var decided = await host.Client.PostAsJsonAsync(
            $"/tracon/api/approvals/{approvalId}/decide",
            new ApprovalDecisionRequest { Approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK);

        var runs = host.Services.GetRequiredService<IRunStore>();

        var resumed = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { SessionId = SessionId }))
                .FirstOrDefault(record => !knownRuns.Contains(record.Id)),
            static record => record is { Status: RunStatus.AwaitingApproval or RunStatus.Completed or RunStatus.Failed },
            "the run resuming the decision to settle");

        return resumed.ShouldNotBeNull();
    }
}
