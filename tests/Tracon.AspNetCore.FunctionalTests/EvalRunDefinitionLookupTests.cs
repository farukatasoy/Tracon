using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An eval run reads its agent's version and definition from the source that serves the agent, and a source that cannot be
/// read is not an agent without a definition.
/// </summary>
/// <remarks>
/// <para>
/// The start looked a version up in the definition store alone, while the job could run the version of any source: a
/// versioned definition source's agent was refused with "no such version". And a source whose listing failed once was read
/// as "this agent has no definition", which ended the run for good on its first attempt. These go through the HTTP
/// endpoint, the real worker and the model provider.
/// </para>
/// </remarks>
public sealed class EvalRunDefinitionLookupTests
{
    private const string Provider = "lookup-model";
    private const string OwnModel = "own-1";
    private const string MeasuredModel = "measured-1";
    private const string SuiteName = "lookup-suite";

    [Fact]
    public async Task A_version_of_a_versioned_definition_source_runs()
    {
        var provider = Models();
        await using var host = await StartAsync(provider, builder => builder.AddAgentDefinitionSource(History("sourced")));
        await SaveSuiteAsync(host, "sourced");

        var run = await RunAsync(host, new { agentVersion = 1 });

        run.GetProperty("status").GetString().ShouldBe("Completed");
        run.GetProperty("agentVersion").GetInt32().ShouldBe(1);
        provider.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().Instructions.ShouldBe("Version one.");
    }

    [Fact]
    public async Task A_version_a_versioned_definition_source_does_not_hold_is_refused()
    {
        await using var host = await StartAsync(Models(), builder => builder.AddAgentDefinitionSource(History("sourced")));
        await SaveSuiteAsync(host, "sourced");

        var problem = await RefusedAsync(host, new { agentVersion = 3 });

        problem.GetProperty("title").GetString().ShouldBe("Version not found");
        problem.GetProperty("detail").GetString().ShouldBe("Agent 'sourced' has no version 3.");
    }

    [Fact]
    public async Task A_version_of_a_source_without_a_history_is_refused_with_the_reason()
    {
        await using var host = await StartAsync(
            Models(),
            static builder => builder.AddAgentDefinitionSource(new InMemoryDefinitionSource("plain-source").Add(Definition("sourced"))));
        await SaveSuiteAsync(host, "sourced");

        var problem = await RefusedAsync(host, new { agentVersion = 1 });

        problem.GetProperty("title").GetString().ShouldBe("Version cannot be selected");
        problem.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("plain-source");
    }

    [Fact]
    public async Task A_version_of_a_source_that_builds_its_own_agents_is_checked_with_that_source()
    {
        var provider = Models();
        await using var host = await StartAsync(provider, builder => builder.AddAgentSource(new VersionedOpaqueSource(provider)));
        await SaveSuiteAsync(host, VersionedOpaqueSource.AgentName);

        (await RefusedAsync(host, new { agentVersion = 3 })).GetProperty("title").GetString().ShouldBe("Version not found");

        var run = await RunAsync(host, new { agentVersion = 2 });

        run.GetProperty("status").GetString().ShouldBe("Completed");
        run.GetProperty("agentVersion").GetInt32().ShouldBe(2);
    }

    [Theory]
    [InlineData("""{"modelId":"measured-1"}""", MeasuredModel)]
    [InlineData("""{}""", OwnModel)]
    public async Task A_source_that_fails_once_costs_an_attempt_and_not_the_run(string body, string expectedModel)
    {
        var provider = Models();
        var source = new FlakySource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(
            provider,
            builder => builder.AddAgentSource(source),
            services => services.AddSingleton<IEvalStore>(new HookedEvalStore(
                new InMemoryEvalStore(),
                static (_, _) => Task.CompletedTask,
                beforeGetRunByJobId: () => release.Task)));
        await SaveParameterizedAgentAsync(host, "stored");
        await SaveSuiteAsync(host, "stored", new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" });

        using var triggered = await TriggerAsync(host, JsonDocument.Parse(body).RootElement);
        triggered.EnsureSuccessStatusCode();
        var started = await TraconTestHost.ReadJsonAsync(triggered);

        // The job waits at its first read. Its first attempt lists the sources twice before it knows the agent's
        // definition: once for the agent's descriptor, once for the definition.
        source.FailNext(2);
        release.SetResult();

        var run = await WaitForEndAsync(host, started.GetProperty("id").GetGuid());

        run.GetProperty("status").GetString().ShouldBe("Completed");
        run.GetProperty("passed").GetInt32().ShouldBe(1);
        run.GetProperty("modelId").GetString().ShouldBe(expectedModel);

        var job = await ReadJobAsync(host, started.GetProperty("jobId").GetGuid());

        job.Attempt.ShouldBe(2);
        provider.Requests.ShouldHaveSingleItem().Options.ShouldNotBeNull().Instructions.ShouldBe("Hello Acme.");
    }

    [Fact]
    public async Task A_start_while_a_source_fails_says_so_and_writes_nothing()
    {
        var source = new FlakySource();
        await using var host = await StartAsync(Models(), builder => builder.AddAgentSource(source));
        await SaveParameterizedAgentAsync(host, "stored");
        await SaveSuiteAsync(host, "stored");

        foreach (object body in new object[] { new { modelId = MeasuredModel }, new { agentVersion = 1 } })
        {
            source.FailNext(int.MaxValue);

            var problem = await RefusedAsync(host, body);

            problem.GetProperty("title").GetString().ShouldBe("Agent source failed");
            var detail = problem.GetProperty("detail").GetString().ShouldNotBeNull();
            detail.ShouldContain("flaky");
            detail.ShouldNotContain(FlakySource.RawText);
        }

        using var runs = await host.Client.GetAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/runs", UriKind.Relative),
            TestContext.Current.CancellationToken);
        (await TraconTestHost.ReadJsonAsync(runs)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_run_with_values_while_a_source_fails_is_not_told_its_parameter_is_unknown()
    {
        var source = new FlakySource();
        await using var host = await StartAsync(Models(), builder => builder.AddAgentSource(source));
        await SaveParameterizedAgentAsync(host, "stored");
        source.FailNext(int.MaxValue);

        using var response = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents/stored/run", UriKind.Relative),
            new AgentRunRequest
            {
                Message = "hi",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" },
            },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var problem = await TraconTestHost.ReadJsonAsync(response);

        problem.GetProperty("title").GetString().ShouldBe("Agent compilation failed");
        problem.GetProperty("detail").GetString().ShouldNotBeNull().ShouldContain("flaky");
    }

    [Fact]
    public async Task An_injection_while_a_source_fails_is_not_told_the_agent_refuses_it()
    {
        var source = new FlakySource();
        await using var host = await StartAsync(Models(), builder => builder.AddAgentSource(source));
        await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(
            Definition("stored") with { AllowMessageInjection = true },
            TestContext.Current.CancellationToken);
        var runId = Guid.NewGuid();
        await host.Services.GetRequiredService<IRunStore>().StartRunAsync(
            new RunStartInfo
            {
                RunId = runId,
                AgentName = "stored",
                StartedAt = DateTimeOffset.UtcNow,
                TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
                Kind = RunKind.Agent,
            },
            TestContext.Current.CancellationToken);
        source.FailNext(1);

        using (var failed = await InjectAsync(host, runId))
        {
            failed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await TraconTestHost.ReadJsonAsync(failed)).GetProperty("title").GetString().ShouldBe("Agent source failed");
        }

        using var accepted = await InjectAsync(host, runId);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private static Task<HttpResponseMessage> InjectAsync(TraconTestHost host, Guid runId)
        => host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/runs/{runId}/inject", UriKind.Relative),
            new { text = "steer" },
            TestContext.Current.CancellationToken);

    private static FakeModelProvider Models()
        => new FakeModelProvider(Provider)
            .WithModel(new ModelDescriptor { Name = OwnModel })
            .WithModel(new ModelDescriptor { Name = MeasuredModel })
            .EchoesUserMessage();

    private static AgentDefinition Definition(string name)
        => TestData.Definition(name) with { Model = new ModelBinding { Provider = Provider, Model = OwnModel } };

    private static VersionedInMemoryDefinitionSource History(string name)
    {
        var source = new VersionedInMemoryDefinitionSource();
        source
            .Add(Definition(name) with { Instructions = "Version one." })
            .Add(Definition(name) with { Instructions = "Version two." });

        return source;
    }

    private static Task<TraconTestHost> StartAsync(
        FakeModelProvider provider,
        Action<ITraconBuilder> agents,
        Action<IServiceCollection>? services = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.AddModelProvider(provider);
                agents(builder);
                builder.UseScheduling(static options =>
                {
                    options.PollInterval = TimeSpan.FromMilliseconds(20);
                    options.MaxAttempts = 3;
                });
            },
            configureServices: services);

    private static async Task SaveParameterizedAgentAsync(TraconTestHost host, string name)
        => await host.Services.GetRequiredService<IAgentDefinitionStore>().SaveAsync(
            Definition(name) with
            {
                Instructions = "Hello {{customer}}.",
                Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
            },
            TestContext.Current.CancellationToken);

    private static async Task SaveSuiteAsync(TraconTestHost host, string agentName, Dictionary<string, string>? parameters = null)
    {
        using (var suite = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/evals/{SuiteName}", UriKind.Relative),
                   new EvalSuiteSaveRequest
                   {
                       AgentName = agentName,
                       Checks = JsonDocument.Parse("""[{"kind":"nonEmpty","minLength":1}]""").RootElement,
                   },
                   TestContext.Current.CancellationToken))
        {
            suite.EnsureSuccessStatusCode();
        }

        using var cases = await host.Client.PutAsJsonAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/cases", UriKind.Relative),
            new[] { new { query = "one", parameters } },
            TestContext.Current.CancellationToken);
        cases.EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> TriggerAsync(TraconTestHost host, object body)
        => host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/evals/{SuiteName}/run", UriKind.Relative),
            body,
            TestContext.Current.CancellationToken);

    private static async Task<JsonElement> RefusedAsync(TraconTestHost host, object body)
    {
        using var response = await TriggerAsync(host, body);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<JsonElement> RunAsync(TraconTestHost host, object body)
    {
        using var triggered = await TriggerAsync(host, body);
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

                return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("run");
            },
            static run => run.GetProperty("status").GetString() is "Completed" or "Failed",
            "the eval run to end");

    private static async Task<JobRecord> ReadJobAsync(TraconTestHost host, Guid jobId)
        => (await host.Services.GetRequiredService<IJobStore>().GetAsync(
            host.Services.GetRequiredService<ITenantContext>().TenantId,
            jobId,
            TestContext.Current.CancellationToken)).ShouldNotBeNull();

    /// <summary>A source ahead of the definition store that holds no agent and whose listing can be made to fail.</summary>
    private sealed class FlakySource : IAgentSource
    {
        public const string RawText = "raw upstream text";

        private int _failures;

        public string Name => "flaky";

        public int Priority => AgentSourcePriority.Database - 50;

        public void FailNext(int listings) => Volatile.Write(ref _failures, listings);

        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _failures) > 0)
            {
                Interlocked.Decrement(ref _failures);
                throw new InvalidOperationException(RawText);
            }

            return new((IReadOnlyList<AgentDescriptor>)[]);
        }

        public ValueTask<AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default)
            => new((AIAgent?)null);
    }

    /// <summary>A source that builds its agents itself and keeps two versions of one.</summary>
    private sealed class VersionedOpaqueSource(FakeModelProvider provider) : IVersionedAgentSource
    {
        public const string AgentName = "built-agent";

        public string Name => "built";

        public int Priority => 500;

        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor { Name = AgentName, Origin = AgentDefinitionOrigin.Custom, SourceName = Name, Version = 2 },
            ]);

        public ValueTask<AIAgent?> ResolveAsync(string agentName, string? culture = null, CancellationToken cancellationToken = default)
            => ResolveVersionAsync(agentName, 2, culture, cancellationToken);

        public ValueTask<AIAgent?> ResolveVersionAsync(
            string agentName,
            int version,
            string? culture = null,
            CancellationToken cancellationToken = default)
            => new(string.Equals(agentName, AgentName, StringComparison.Ordinal) && version is 1 or 2
                ? new ChatClientAgent(provider.CreateChatClient(new ModelBinding { Provider = Provider, Model = OwnModel }), name: AgentName)
                : null);
    }
}
