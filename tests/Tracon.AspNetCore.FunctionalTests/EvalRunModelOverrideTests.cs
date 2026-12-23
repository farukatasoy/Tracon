using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An eval run that names a <c>modelId</c> measures that model: every case run calls it, and the run records it.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint used to write <c>modelId</c> on the eval run and on nothing else: every case ran on the agent's own
/// model, and the record said another model had passed. These read the whole chain, the HTTP endpoint, the real worker
/// and the model provider, so what the provider was asked for and what the case run recorded are both checked.
/// </para>
/// </remarks>
public sealed class EvalRunModelOverrideTests
{
    private const string Provider = "override-model";
    private const string OwnModel = "own-1";
    private const string MeasuredModel = "measured-1";

    [Fact]
    public async Task Every_case_run_of_a_run_with_a_modelId_calls_that_model()
    {
        var provider = Models();
        await using var host = await StartAsync(provider, builder => builder.AddAgent(Definition("plain")));
        await SaveSuiteAsync(host, "plain-suite", "plain", [new { query = "one" }, new { query = "two" }]);

        var detail = await RunAsync(host, "plain-suite", new { modelId = MeasuredModel });

        Status(detail).ShouldBe("Completed");
        detail.GetProperty("run").GetProperty("modelId").GetString().ShouldBe(MeasuredModel);
        (await CaseRunsAsync(host, detail)).Select(static run => run.ModelId).ShouldBe([MeasuredModel, MeasuredModel]);
        Asked(provider).ShouldBe([MeasuredModel, MeasuredModel]);
    }

    [Fact]
    public async Task A_parameterized_agent_runs_every_case_on_the_modelId_with_its_own_values()
    {
        var provider = Models();
        await using var host = await StartAsync(
            provider,
            builder => builder.AddAgent(Definition("parameterized") with
            {
                Instructions = "Answer {{customer}}.",
                Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
            }));
        await SaveSuiteAsync(
            host,
            "parameterized-suite",
            "parameterized",
            [
                new { query = "one", parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" } },
                new { query = "two", parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Globex" } },
            ]);

        var detail = await RunAsync(host, "parameterized-suite", new { modelId = MeasuredModel });

        Status(detail).ShouldBe("Completed");
        detail.GetProperty("run").GetProperty("passed").GetInt32().ShouldBe(2);
        (await CaseRunsAsync(host, detail)).Select(static run => run.ModelId).ShouldBe([MeasuredModel, MeasuredModel]);
        Asked(provider).ShouldBe([MeasuredModel, MeasuredModel]);
        provider.Requests.Select(static request => request.Options?.Instructions)
            .ShouldBe(["Answer Acme.", "Answer Globex."]);
    }

    [Fact]
    public async Task A_pinned_version_runs_on_the_modelId_with_that_versions_instructions()
    {
        var provider = Models();
        await using var host = await StartAsync(provider, static _ => { });
        await CreateAgentAsync(host, "stored", "Version one.", OwnModel);
        await UpdateAgentAsync(host, "stored", "Version two.", "other-1");
        await SaveSuiteAsync(host, "stored-suite", "stored", [new { query = "one" }]);

        var detail = await RunAsync(host, "stored-suite", new { modelId = MeasuredModel, agentVersion = 1 });

        Status(detail).ShouldBe("Completed");
        detail.GetProperty("run").GetProperty("modelId").GetString().ShouldBe(MeasuredModel);

        var caseRun = (await CaseRunsAsync(host, detail)).ShouldHaveSingleItem();

        caseRun.ModelId.ShouldBe(MeasuredModel);
        caseRun.AgentVersion.ShouldBe(1);

        var request = provider.Requests.ShouldHaveSingleItem();

        request.Options.ShouldNotBeNull().ModelId.ShouldBe(MeasuredModel);
        request.Options.Instructions.ShouldBe("Version one.");
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"modelId":null}""")]
    [InlineData("""{"modelId":""}""")]
    [InlineData("""{"modelId":"  "}""")]
    public async Task A_run_that_names_no_model_runs_and_records_the_agents_own(string body)
    {
        var provider = Models();
        await using var host = await StartAsync(provider, builder => builder.AddAgent(Definition("plain")));
        await SaveSuiteAsync(host, "plain-suite", "plain", [new { query = "one" }]);

        var detail = await RunAsync(host, "plain-suite", JsonDocument.Parse(body).RootElement);

        Status(detail).ShouldBe("Completed");
        detail.GetProperty("run").GetProperty("modelId").GetString().ShouldBe(OwnModel);
        (await CaseRunsAsync(host, detail)).ShouldHaveSingleItem().ModelId.ShouldBe(OwnModel);
        Asked(provider).ShouldBe([OwnModel]);
    }

    [Fact]
    public async Task A_definition_source_agent_runs_on_the_modelId()
    {
        var provider = Models();
        await using var host = await StartAsync(
            provider,
            builder => builder.AddAgentDefinitionSource(new InMemoryDefinitionSource().Add(Definition("sourced"))));
        await SaveSuiteAsync(host, "sourced-suite", "sourced", [new { query = "one" }]);

        // The agent detail returns no definition for this agent, so a client cannot tell from it that the model can change.
        using (var agent = await host.Client.GetAsync(
                   new Uri("/tracon/api/agents/sourced", UriKind.Relative),
                   TestContext.Current.CancellationToken))
        {
            var body = await TraconTestHost.ReadJsonAsync(agent);

            body.GetProperty("descriptor").GetProperty("origin").GetString().ShouldBe("Custom");
            (body.TryGetProperty("definition", out var definition) && definition.ValueKind != JsonValueKind.Null).ShouldBeFalse();
        }

        var detail = await RunAsync(host, "sourced-suite", new { modelId = MeasuredModel });

        Status(detail).ShouldBe("Completed");
        (await CaseRunsAsync(host, detail)).ShouldHaveSingleItem().ModelId.ShouldBe(MeasuredModel);
        Asked(provider).ShouldBe([MeasuredModel]);
    }

    [Fact]
    public async Task A_job_whose_agent_is_gone_before_it_runs_fails_for_good_without_a_model_call()
    {
        var provider = Models();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .AddModelProvider(provider)
                .UseScheduling(static options =>
                {
                    Fast(options);
                    options.MaxAttempts = 3;
                }),
            configureServices: services => services.AddSingleton<IEvalStore>(new HookedEvalStore(
                new InMemoryEvalStore(),
                static (_, _) => Task.CompletedTask,
                beforeGetRunByJobId: () => release.Task)));
        await CreateAgentAsync(host, "short-lived", "Reply briefly.", OwnModel);
        await SaveSuiteAsync(host, "short-lived-suite", "short-lived", [new { query = "one" }]);

        Guid evalRunId;
        Guid jobId;

        using (var triggered = await TriggerAsync(host, "short-lived-suite", new { modelId = MeasuredModel }))
        {
            triggered.EnsureSuccessStatusCode();
            var run = await TraconTestHost.ReadJsonAsync(triggered);
            evalRunId = run.GetProperty("id").GetGuid();
            jobId = run.GetProperty("jobId").GetGuid();
        }

        // The job is queued and waits at its first read: the agent goes away before the job reads its definition.
        using (var deleted = await host.Client.DeleteAsync(
                   new Uri("/tracon/api/agents/short-lived", UriKind.Relative),
                   TestContext.Current.CancellationToken))
        {
            deleted.EnsureSuccessStatusCode();
        }

        release.SetResult();

        var job = await WaitForFailedJobAsync(host, jobId);

        job.ErrorMessage.ShouldNotBeNull().ShouldStartWith("eval-run.model-not-selectable");
        job.Attempt.ShouldBe(1, "another attempt would find no definition either");

        var detail = await WaitForEndAsync(host, evalRunId);

        Status(detail).ShouldBe("Failed");
        provider.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sub_agent_keeps_its_own_model()
    {
        var provider = new FakeModelProvider(Provider)
            .ForModel(MeasuredModel, static script => script
                .CallsTool("background_agents_start_task", new { agentName = "helper", input = "look", description = "look" })
                .CallsTool("background_agents_wait_for_first_completion", new { taskIds = new[] { 1 } })
                .RespondsWith("done"))
            .ForModel("child-1", static script => script.RespondsWith("helped"));
        await using var host = await StartAsync(
            provider,
            builder => builder
                .AddAgent(Definition("helper") with { Model = new ModelBinding { Provider = Provider, Model = "child-1" } })
                .AddAgent(Definition("lead") with { CallableAgents = ["helper"] }));
        await SaveSuiteAsync(host, "lead-suite", "lead", [new { query = "one" }]);

        var detail = await RunAsync(host, "lead-suite", new { modelId = MeasuredModel });

        Status(detail).ShouldBe("Completed");
        Asked(provider).ShouldAllBe(static model =>
            string.Equals(model, MeasuredModel, StringComparison.Ordinal) || string.Equals(model, "child-1", StringComparison.Ordinal));
        Asked(provider).Count(static model => string.Equals(model, "child-1", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public async Task A_run_with_a_modelId_does_not_fall_back_to_another_model()
    {
        var primary = new FailingModelProvider("primary", OwnModel, MeasuredModel);
        var fallback = new FakeModelProvider("fallback").RespondsWith("a fallback answer", "another fallback answer");
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .AddModelProvider(primary)
                    .AddModelProvider(fallback)
                    .AddAgent(Definition("fallback-agent") with
                    {
                        Model = new ModelBinding
                        {
                            Provider = "primary",
                            Model = OwnModel,
                            Fallbacks = [new ModelFallback { Provider = "fallback", Model = "fallback-1" }],
                        },
                    })
                    .UseScheduling(Fast);
            });
        await SaveSuiteAsync(host, "fallback-suite", "fallback-agent", [new { query = "one" }]);

        // Without a modelId the agent's own chain runs: the outage of its model is answered by the fallback.
        var own = await RunAsync(host, "fallback-suite", new { });

        own.GetProperty("run").GetProperty("passed").GetInt32().ShouldBe(1);
        fallback.Requests.Count.ShouldBe(1);

        var measured = await RunAsync(host, "fallback-suite", new { modelId = MeasuredModel });

        Status(measured).ShouldBe("Completed");
        measured.GetProperty("run").GetProperty("failed").GetInt32().ShouldBe(1);
        fallback.Requests.Count.ShouldBe(1, "a run that measures one model is not answered by another");
        (await CaseRunsAsync(host, measured)).ShouldHaveSingleItem().ModelId.ShouldBe(MeasuredModel);
    }

    [Fact]
    public async Task A_model_that_rejects_a_field_of_the_definition_fails_the_run_with_the_reason()
    {
        var provider = Models().WithModel(new ModelDescriptor { Name = "no-sampling-1", SupportsSampling = false });
        await using var host = await StartAsync(
            provider,
            builder => builder.AddAgent(Definition("sampling") with
            {
                Model = new ModelBinding { Provider = Provider, Model = OwnModel, Temperature = 0.2f },
            }),
            maxAttempts: 1);
        await SaveSuiteAsync(host, "sampling-suite", "sampling", [new { query = "one" }]);

        var detail = await RunAsync(host, "sampling-suite", new { modelId = "no-sampling-1" });

        Status(detail).ShouldBe("Failed");
        provider.Requests.ShouldBeEmpty();

        var job = await WaitForFailedJobAsync(host, detail.GetProperty("run").GetProperty("jobId").GetGuid());

        job.ErrorMessage.ShouldNotBeNull().ShouldContain("no-sampling-1");
    }

    [Theory]
    [InlineData("factory-agent")]
    [InlineData("declared-factory-agent")]
    [InlineData("opaque-agent")]
    public async Task An_agent_without_a_definition_refuses_a_modelId_and_writes_nothing(string agentName)
    {
        await using var host = await StartAsync(
            Models(),
            static builder => builder
                .AddAgent("factory-agent", static _ => new SilentAgent())
                .AddAgent(
                    "declared-factory-agent",
                    new ModelBinding { Provider = Provider, Model = OwnModel },
                    static context => context.ChatClient.AsAIAgent(name: context.AgentName))
                .AddAgentSource(new OpaqueSource()));
        await SaveSuiteAsync(host, "opaque-suite", agentName, [new { query = "one" }]);

        using var response = await TriggerAsync(host, "opaque-suite", new { modelId = MeasuredModel });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);

        problem.GetProperty("title").GetString().ShouldBe("Model cannot be changed");
        problem.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("no definition");
        await ShouldHaveWrittenNothingAsync(host, "opaque-suite");
    }

    [Fact]
    public async Task A_modelId_for_an_agent_that_does_not_exist_is_refused_and_writes_nothing()
    {
        await using var host = await StartAsync(Models(), static _ => { });
        await SaveSuiteAsync(host, "gone-suite", "gone-agent", [new { query = "one" }]);

        using var response = await TriggerAsync(host, "gone-suite", new { modelId = MeasuredModel });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await TraconTestHost.ReadJsonAsync(response)).GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("gone-agent");
        await ShouldHaveWrittenNothingAsync(host, "gone-suite");
    }

    private static FakeModelProvider Models()
        => new FakeModelProvider(Provider)
            .WithModel(new ModelDescriptor { Name = OwnModel })
            .WithModel(new ModelDescriptor { Name = MeasuredModel })
            .WithModel(new ModelDescriptor { Name = "other-1" })
            .EchoesUserMessage();

    private static AgentDefinition Definition(string name)
        => TestData.Definition(name) with { Model = new ModelBinding { Provider = Provider, Model = OwnModel } };

    private static void Fast(TraconSchedulingOptions options) => options.PollInterval = TimeSpan.FromMilliseconds(20);

    private static Task<TraconTestHost> StartAsync(FakeModelProvider provider, Action<ITraconBuilder> agents, int? maxAttempts = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddModelProvider(provider);
                agents(builder);
                builder.UseScheduling(options =>
                {
                    Fast(options);

                    if (maxAttempts is { } max)
                    {
                        options.MaxAttempts = max;
                    }
                });
            });

    private static List<string?> Asked(FakeModelProvider provider)
        => [.. provider.Requests.Select(static request => request.Options?.ModelId)];

    private static async Task SaveSuiteAsync(TraconTestHost host, string suiteName, string agentName, object[] cases)
    {
        using (var suite = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/evals/{suiteName}", UriKind.Relative),
                   new EvalSuiteSaveRequest
                   {
                       AgentName = agentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   },
                   TestContext.Current.CancellationToken))
        {
            suite.EnsureSuccessStatusCode();
        }

        using var saved = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/evals/{suiteName}/cases", UriKind.Relative),
            cases,
            TestContext.Current.CancellationToken);
        saved.EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> TriggerAsync<TBody>(TraconTestHost host, string suiteName, TBody body)
        => host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/evals/{suiteName}/run", UriKind.Relative),
            body,
            TestContext.Current.CancellationToken);

    private static async Task<JsonElement> RunAsync<TBody>(TraconTestHost host, string suiteName, TBody body)
    {
        using var triggered = await TriggerAsync(host, suiteName, body);
        triggered.IsSuccessStatusCode.ShouldBeTrue(await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await WaitForEndAsync(host, (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid());
    }

    private static Task<JsonElement> WaitForEndAsync(TraconTestHost host, Guid evalRunId)
        => WaitUntil.ValueAsync(
            async () =>
            {
                using var response = await host.Client.GetAsync(
                    new Uri($"/tracon/api/evals/runs/{evalRunId}", UriKind.Relative),
                    TestContext.Current.CancellationToken);

                return await TraconTestHost.ReadJsonAsync(response);
            },
            static detail => Status(detail) is "Completed" or "Failed",
            "the eval run to end");

    private static Task<JobRecord> WaitForFailedJobAsync(TraconTestHost host, Guid jobId)
        => WaitUntil.ValueAsync(
            async () => (await host.Services.GetRequiredService<IJobStore>().GetAsync(
                    host.Services.GetRequiredService<ITenantContext>().TenantId,
                    jobId,
                    TestContext.Current.CancellationToken)).ShouldNotBeNull(),
            static job => job.Status == JobStatus.Failed,
            "the eval job to fail");

    private static string? Status(JsonElement detail) => detail.GetProperty("run").GetProperty("status").GetString();

    private static async Task<IReadOnlyList<RunRecord>> CaseRunsAsync(TraconTestHost host, JsonElement detail)
    {
        var store = host.Services.GetRequiredService<IRunStore>();
        var runs = new List<RunRecord>();

        foreach (var result in detail.GetProperty("results").EnumerateArray())
        {
            var run = await store.GetRunAsync(result.GetProperty("runId").GetGuid(), TestContext.Current.CancellationToken);
            runs.Add(run.ShouldNotBeNull());
        }

        return runs;
    }

    private static async Task ShouldHaveWrittenNothingAsync(TraconTestHost host, string suiteName)
    {
        using var runs = await host.Client.GetAsync(
            new Uri($"/tracon/api/evals/{suiteName}/runs", UriKind.Relative),
            TestContext.Current.CancellationToken);

        (await TraconTestHost.ReadJsonAsync(runs)).GetArrayLength().ShouldBe(0);

        var jobs = await host.Services.GetRequiredService<IJobStore>().QueryAsync(
            new JobQuery
            {
                TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
                HandlerKey = JobHandlerKeys.Eval,
            },
            TestContext.Current.CancellationToken);

        jobs.ShouldBeEmpty();
    }

    private static async Task CreateAgentAsync(TraconTestHost host, string name, string instructions, string model)
    {
        using var created = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            Request(name, instructions, model),
            TestContext.Current.CancellationToken);
        created.EnsureSuccessStatusCode();
    }

    private static async Task UpdateAgentAsync(TraconTestHost host, string name, string instructions, string model)
    {
        using var updated = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/agents/{name}", UriKind.Relative),
            Request(name, instructions, model),
            TestContext.Current.CancellationToken);
        updated.EnsureSuccessStatusCode();
    }

    private static AgentDefinitionRequest Request(string name, string instructions, string model)
        => TestData.Request(name, instructions) with { Model = new ModelBinding { Provider = Provider, Model = model } };

    /// <summary>An agent a host factory built, with no model of its own.</summary>
    private sealed class SilentAgent : DelegatingAIAgent
    {
        public SilentAgent()
            : base(new FakeModelProvider("silent").RespondsWith("quiet")
                .CreateChatClient(new ModelBinding { Provider = "silent", Model = "fake-model" })
                .AsAIAgent(name: "factory-agent"))
        {
        }
    }

    /// <summary>An agent source that builds its agent itself: it lists the name and has no definition to compile.</summary>
    private sealed class OpaqueSource : IAgentSource
    {
        public string Name => "opaque";

        public int Priority => 500;

        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor { Name = "opaque-agent", Origin = AgentDefinitionOrigin.Custom, SourceName = Name },
            ]);

        public ValueTask<AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default)
            => new(string.Equals(agentName, "opaque-agent", StringComparison.Ordinal) ? new SilentAgent() : (AIAgent?)null);
    }

    /// <summary>A provider whose named models answer with a transient provider failure.</summary>
    private sealed class FailingModelProvider(string name, params string[] failing) : IModelProvider
    {
        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [.. failing.Select(static model => new ModelDescriptor { Name = model })];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(failing.Contains(binding.Model, StringComparer.Ordinal));

        private sealed class Client(bool fails) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => fails
                    ? throw Outage()
                    : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "an answer")));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();

                if (fails)
                {
                    throw Outage();
                }

                yield return new ChatResponseUpdate(ChatRole.Assistant, "an answer");
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
                // Nothing to release.
            }

            private static HttpRequestException Outage()
                => new("Response status code does not indicate success: 503 (Service Unavailable).", inner: null, HttpStatusCode.ServiceUnavailable);
        }
    }
}
