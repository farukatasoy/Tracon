using System.Net;
using System.Net.Http.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as ToolBudgetGateTests.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The on-demand file text search (<c>TextSearchTime.OnDemand</c>) runs through the tool chain like every other
/// tool: the authorization handler and the tenant tool policy decide, the run tree budget, the tool timeout, the
/// output limit and cancellation apply, the call is recorded, and each tenant searches only its own files.
/// </summary>
/// <remarks>
/// <para>
/// The framework adds the search tool itself, outside the tool registry, so without the wrapper it reaches the
/// model as a bare function and none of these rules apply. Each scenario crosses the DI boundary (the file store
/// and the handlers are the host's registrations), the HTTP boundary (the tenant comes from the request) and the
/// stream (the call runs inside the tool-call loop, where the run scope is ambient).
/// </para>
/// </remarks>
public sealed class TextSearchOnDemandGovernanceTests
{
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string Provider = "files-model";
    private const string Model = "files-1";
    private const string AgentName = "reader";
    private const string SearchTool = "search_files";
    private const string Fact = "Invoice FILE-7841 was paid on Monday.";

    private static readonly object Query = new { userQuestion = "invoice FILE-7841" };

    [Fact]
    public async Task The_search_runs_only_when_the_model_calls_it_and_is_recorded_as_a_tool_call()
    {
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg
            .RespondsWith("No search needed.")
            .CallsTool(SearchTool, Query)
            .EchoesLastToolResult("Found: "));
        await using var host = await StartAsync(model, files);
        await SeedAsync(files, "default");

        var first = await RunAsync(host, message: "hello");

        first.ShouldContain("No search needed.");
        files.Searches.ShouldBe(0, "the store was searched although the model did not ask");
        model.Requests[0].Options!.Tools!.Select(static tool => tool.Name).ShouldContain(SearchTool, StringComparer.Ordinal);
        model.Requests[0].Messages.ShouldAllBe(message => !message.Text.Contains(Fact, StringComparison.Ordinal));

        var second = await RunAsync(host, message: "was invoice FILE-7841 paid?");

        files.Searches.ShouldBe(1);
        second.ShouldContain("Invoice FILE-7841 was paid on Monday.");
        second.ShouldContain("invoice.txt");

        var run = await LatestRunAsync(host);
        var events = await OutputTruncationTests.EventsAsync(host, run.Id);

        events.Where(static e => e.Type is RunEventType.ToolInvoking or RunEventType.ToolInvoked)
            .Select(static e => (e.Type, e.ToolName))
            .ShouldBe([(RunEventType.ToolInvoking, SearchTool), (RunEventType.ToolInvoked, SearchTool)]);
        (await CallsAsync(host, run.Id)).ShouldHaveSingleItem().Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task A_search_before_each_turn_offers_no_tool_and_adds_the_results_to_the_context()
    {
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg.RespondsWith("ok"));
        await using var host = await StartAsync(model, files, time: TextSearchTime.BeforeEachTurn);
        await SeedAsync(files, "default");

        await RunAsync(host, message: "was invoice FILE-7841 paid?");

        files.Searches.ShouldBe(1);
        model.Requests.ShouldHaveSingleItem().Options!.Tools.ShouldBeNull();
        model.Requests[0].Messages.ShouldContain(message => message.Text.Contains(Fact, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_citations_prompt_of_the_definition_follows_the_results()
    {
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg.CallsTool(SearchTool, Query).EchoesLastToolResult());
        await using var host = await StartAsync(model, files, citations: "Name the file of every fact.");
        await SeedAsync(files, "default");

        var stream = await RunAsync(host);

        stream.ShouldContain("Name the file of every fact.");
    }

    [Fact]
    public async Task A_denying_handler_keeps_the_query_from_the_store_and_is_asked_in_the_runs_tenant()
    {
        var files = new ProbeFileStore();
        var handler = new RecordingHandler(ToolAuthorizationResult.Deny("The files are closed for you."));
        await using var host = await StartAsync(
            Script(cfg => cfg.CallsTool(SearchTool, Query).EchoesLastToolResult()),
            files,
            configureServices: services => services.AddSingleton<IToolAuthorizationHandler>(handler));
        await SeedAsync(files, "tenant-b");

        var stream = await RunAsync(host, tenant: "tenant-b");

        files.Searches.ShouldBe(0, "the store was searched after the handler denied the call");
        handler.Seen.ShouldHaveSingleItem().ShouldBe((SearchTool, ToolEffect.Read, "tenant-b"));
        stream.ShouldContain("The files are closed for you.");

        var run = await LatestRunAsync(host, "tenant-b");
        (await CallsAsync(host, run.Id, "tenant-b")).ShouldHaveSingleItem().AuthorizationDenied.ShouldBeTrue();
    }

    [Fact]
    public async Task A_tenant_tool_policy_that_does_not_list_the_search_refuses_it()
    {
        var files = new ProbeFileStore();
        await using var host = await StartAsync(
            Script(cfg => cfg
                .CallsTool(SearchTool, Query)
                .RespondsWith("refused turn")
                .CallsTool(SearchTool, Query)
                .EchoesLastToolResult()),
            files);
        await SeedAsync(files, "default");
        var policies = host.Services.GetRequiredService<ITenantToolPolicyStore>();

        await policies.UpsertAsync("default", ["some_other_tool"], [], TestContext.Current.CancellationToken);
        await RunAsync(host);

        files.Searches.ShouldBe(0, "a tool the tenant's policy does not list reached the store");

        // The control: the same tool, listed by its name.
        await policies.UpsertAsync("default", [SearchTool], [], TestContext.Current.CancellationToken);
        var allowed = await RunAsync(host);

        files.Searches.ShouldBe(1);
        allowed.ShouldContain("Invoice FILE-7841");
    }

    [Fact]
    public async Task The_search_does_not_start_once_the_turn_that_asked_for_it_spent_the_token_budget()
    {
        var files = new ProbeFileStore();
        await using var host = await StartAsync(
            Script(cfg => cfg.CallsTools(inputTokens: 400, outputTokens: 200, (SearchTool, Query))),
            files,
            configureServices: services => services.Configure<TraconOptions>(options => options.AgentGraph.MaxTotalTokens = 500));
        await SeedAsync(files, "default");

        await RunAsync(host, expectSuccess: false);

        files.Searches.ShouldBe(0, "the search started although the budget was spent");

        var run = await LatestRunAsync(host);
        var call = (await CallsAsync(host, run.Id)).ShouldHaveSingleItem();

        call.Succeeded.ShouldBeFalse();
        call.Error.ShouldNotBeNull().ShouldContain("token budget is exhausted");
    }

    [Fact]
    public async Task A_store_that_hangs_ends_at_the_tool_timeout_and_the_run_goes_on()
    {
        var files = new ProbeFileStore { Hang = true };
        var clock = new ManualClock();
        await using var host = await StartAsync(
            Script(cfg => cfg.CallsTool(SearchTool, Query).EchoesLastToolResult()),
            files,
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.Configure<TraconOptions>(options => options.Tools.DefaultTimeout = TimeSpan.FromMilliseconds(200));
            });

        var running = RunAsync(host);

        await clock.AdvanceUntilAsync(running, within: TimeSpan.FromMilliseconds(200));

        var stream = await running;

        stream.ShouldContain("Tool 'search_files' did not complete within 200ms.");

        var run = await LatestRunAsync(host);
        (await CallsAsync(host, run.Id)).ShouldHaveSingleItem().TimedOut.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancelling_the_run_cancels_the_search()
    {
        var files = new ProbeFileStore { Hang = true };
        await using var host = await StartAsync(
            Script(cfg => cfg.CallsTool(SearchTool, Query).EchoesLastToolResult()),
            files);

        var running = RunAsync(host, expectSuccess: false);
        await files.SearchStarted.Task.WaitAsync(TestContext.Current.CancellationToken);

        var runs = await host.Client.GetFromJsonAsync<List<RunRecord>>(
            new Uri("/tracon/api/runs", UriKind.Relative), TestContext.Current.CancellationToken);
        using var cancelled = await host.Client.PostAsync(
            new Uri($"/tracon/api/runs/{runs.ShouldHaveSingleItem().Id}/cancel", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        cancelled.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await files.SearchCancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
        await running;

        (await LatestRunAsync(host)).Status.ShouldBe(RunStatus.Canceled);
    }

    [Fact]
    public async Task A_large_result_is_trimmed_at_the_output_limit()
    {
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg.CallsTool(SearchTool, Query).RespondsWith("read"));
        await using var host = await StartAsync(
            model,
            files,
            configureServices: services => services.Configure<TraconOptions>(options => options.Tools.DefaultMaxOutputBytes = 256));
        // The store returns a short snippet per file, so it is many files that make the result large.
        for (var index = 0; index < 20; index++)
        {
            await files.WriteAsync($"default/{AgentName}/note-{index}.txt", Fact);
        }

        await RunAsync(host);

        var result = model.Requests[1].Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .ShouldHaveSingleItem()
            .Result as string;

        result.ShouldNotBeNull();
        System.Text.Encoding.UTF8.GetByteCount(result).ShouldBeLessThanOrEqualTo(256);
    }

    [Fact]
    public async Task A_store_that_fails_costs_the_search_and_not_the_run()
    {
        var files = new ProbeFileStore { Failure = new IOException("the file store is down") };
        await using var host = await StartAsync(
            Script(cfg => cfg.CallsTool(SearchTool, Query).RespondsWith("answered without the files")),
            files);

        var stream = await RunAsync(host);

        stream.ShouldContain("answered without the files");

        var run = await LatestRunAsync(host);
        run.Status.ShouldBe(RunStatus.Completed);
        (await CallsAsync(host, run.Id)).ShouldHaveSingleItem().Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task Another_tenant_of_the_same_agent_name_does_not_find_the_files()
    {
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg
            .CallsTool(SearchTool, Query)
            .RespondsWith("tenant-b answered")
            .CallsTool(SearchTool, Query)
            .RespondsWith("tenant-a answered"));
        await using var host = await StartAsync(model, files);
        await SeedAsync(files, "tenant-a");

        await RunAsync(host, tenant: "tenant-b");

        LastToolResult(model.Requests[1]).ShouldNotContain("Invoice FILE-7841 was paid", Case.Sensitive, "tenant-b read tenant-a's file");

        await RunAsync(host, tenant: "tenant-a");

        LastToolResult(model.Requests[3]).ShouldContain("Invoice FILE-7841 was paid");
        files.SearchedDirectories.ShouldBe(["tenant-b/reader", "tenant-a/reader"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agent_with_an_extension_runs_the_search_and_the_extensions_tool_through_the_chain_once_each(bool harness)
    {
        // An agent with an extension has a second place where tools go through the chain. The search is chained
        // already, so it must be neither chained again nor refused as a tool that appeared during the loop.
        var files = new ProbeFileStore();
        var handler = new RecordingHandler(ToolAuthorizationResult.Allow());
        var note = AIFunctionFactory.Create(static () => "noted", "probe_note");
        var model = Script(cfg => cfg.CallsTool(SearchTool, Query).CallsTool("probe_note").EchoesLastToolResult());
        await using var host = await StartAsync(
            model,
            files,
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            configureServices: services => services.AddSingleton<IToolAuthorizationHandler>(handler),
            extension: context => AddContextProvider(context, new ToolProvider(note)));
        await SeedAsync(files, "default");

        var stream = await RunAsync(host);

        stream.ShouldContain("noted");
        files.Searches.ShouldBe(1);
        handler.Seen.Select(static call => call.Tool).ShouldBe([SearchTool, "probe_note"]);
        LastToolResult(model.Requests[1]).ShouldContain("Invoice FILE-7841 was paid");

        var run = await LatestRunAsync(host);
        run.Status.ShouldBe(RunStatus.Completed);
        (await CallsAsync(host, run.Id)).Select(static call => (call.ToolName, call.Succeeded))
            .ShouldBe([(SearchTool, true), ("probe_note", true)], ignoreOrder: true);
    }

    [Fact]
    public async Task An_approval_policy_for_the_search_holds_the_call_before_the_store_is_read()
    {
        // The documentation says a code-defined policy holds the tools Tracon adds to a run, this one included.
        var files = new ProbeFileStore();
        var model = Script(cfg => cfg.CallsTool(SearchTool, Query).RespondsWith("answered"));
        await using var host = await StartAsync(
            model,
            files,
            configureTracon: static builder => builder.AddToolApprovalPolicy(SearchTool, static _ => ToolApprovalPolicyDecision.Required));
        await SeedAsync(files, "default");

        // An approval is the input of the session's next turn: without a session the run would be failed as unanswerable.
        await RunAsync(host, session: "approval-session");

        var latest = await WaitUntil.ValueAsync(
            async () =>
            {
                using (AmbientTenantScope.Begin("default"))
                {
                    var runs = await host.Services.GetRequiredService<IRunStore>()
                        .QueryRunsAsync(new RunQuery { AgentName = AgentName }, TestContext.Current.CancellationToken);

                    return runs.Count == 1 ? runs[0] : null;
                }
            },
            static run => run is { Status: not RunStatus.Running },
            "the run to stop");

        latest!.Status.ShouldBe(RunStatus.AwaitingApproval, latest.Error?.ToString());
        files.Searches.ShouldBe(0, "the store was read before anyone approved the search");
    }

    [Fact]
    public async Task A_harness_agent_searches_on_demand_through_the_chain_too()
    {
        var files = new ProbeFileStore();
        var handler = new RecordingHandler(ToolAuthorizationResult.Allow());
        var model = Script(cfg => cfg.CallsTool(SearchTool, Query).EchoesLastToolResult());
        await using var host = await StartAsync(
            model,
            files,
            harness: new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true },
            configureServices: services => services.AddSingleton<IToolAuthorizationHandler>(handler));
        await SeedAsync(files, "default");

        var stream = await RunAsync(host);

        stream.ShouldContain("Invoice FILE-7841");
        model.Requests[0].Options!.Tools!.Select(static tool => tool.Name).ShouldBe([SearchTool]);
        handler.Seen.ShouldHaveSingleItem().Tool.ShouldBe(SearchTool);
    }

    private static string LastToolResult(Tracon.Testing.FakeModelRequest request)
        => request.Messages.SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Last()
            .Result?.ToString() ?? string.Empty;

    private static FakeModelProvider Script(Action<Tracon.Testing.FakeModelProvider> configure)
        => new FakeModelProvider(Provider)
            .WithModel(new ModelDescriptor { Name = Model })
            .ForModel(Model, configure);

    private static Task SeedAsync(AgentFileStore files, string tenant)
        => files.WriteAsync($"{tenant}/{AgentName}/invoice.txt", Fact);

    private static Task<TraconTestHost> StartAsync(
        FakeModelProvider model,
        ProbeFileStore files,
        TextSearchTime time = TextSearchTime.OnDemand,
        string? citations = null,
        HarnessSettings? harness = null,
        Action<IServiceCollection>? configureServices = null,
        Action<AgentExtensionContext>? extension = null,
        Action<ITraconBuilder>? configureTracon = null)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder
                    .UseTenancy(static options =>
                    {
                        options.Enabled = true;
                        options.AllowHeaderResolution = true;
                    })
                    .AddModelProvider(model)
                    .AddAgentExtension("probe", extension ?? (static _ => { }))
                    .AddAgent(new AgentDefinition
                    {
                        ExtensionNames = extension is null ? [] : ["probe"],
                        Name = AgentName,
                        Instructions = "Answer from the files.",
                        Model = new ModelBinding { Provider = Provider, Model = Model },
                        Memory = new MemorySettings
                        {
                            EnableTextSearch = true,
                            TextSearchTime = time,
                            TextSearchCitationsPrompt = citations,
                        },
                        Harness = harness,
                        Origin = AgentDefinitionOrigin.Code,
                    });
                configureTracon?.Invoke(builder);
            },
            configureServices: services =>
            {
                services.AddSingleton<AgentFileStore>(files);
                configureServices?.Invoke(services);
            });

    private static async Task<string> RunAsync(
        TraconTestHost host,
        string message = "was invoice FILE-7841 paid?",
        string? tenant = null,
        bool expectSuccess = true,
        string? session = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = session }),
        };

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        if (expectSuccess)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        }

        return body;
    }

    // Read from the store under the run's own tenant: the HTTP API would answer for the default tenant.
    private static async Task<RunRecord> LatestRunAsync(TraconTestHost host, string tenant = "default")
    {
        var latest = await WaitUntil.ValueAsync(
            async () =>
            {
                using (AmbientTenantScope.Begin(tenant))
                {
                    var runs = await host.Services.GetRequiredService<IRunStore>()
                        .QueryRunsAsync(new RunQuery { AgentName = AgentName }, TestContext.Current.CancellationToken);

                    return runs.OrderByDescending(static run => run.StartedAt).FirstOrDefault();
                }
            },
            static run => run is { Status: RunStatus.Completed or RunStatus.Failed or RunStatus.Canceled },
            "the latest run to reach a terminal status");

        return latest!;
    }

    private static async Task<IReadOnlyList<ToolInvocationRecord>> CallsAsync(TraconTestHost host, Guid runId, string tenant = "default")
    {
        using (AmbientTenantScope.Begin(tenant))
        {
            return await host.Services.GetRequiredService<IRunStore>().ListToolInvocationsAsync(runId, TestContext.Current.CancellationToken);
        }
    }

    private static void AddContextProvider(AgentExtensionContext context, AIContextProvider provider)
    {
        if (context.ChatAgentOptions is { } chat)
        {
            chat.AIContextProviders = [.. chat.AIContextProviders ?? [], provider];
        }
        else if (context.HarnessAgentOptions is { } harness)
        {
            harness.AIContextProviders = [.. harness.AIContextProviders ?? [], provider];
        }
    }

    private sealed class ToolProvider(params AITool[] tools) : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Tools = tools });
    }

    private sealed class RecordingHandler(ToolAuthorizationResult answer) : IToolAuthorizationHandler
    {
        private readonly List<(string Tool, ToolEffect Effect, string Tenant)> _seen = [];

        public IReadOnlyList<(string Tool, ToolEffect Effect, string Tenant)> Seen
        {
            get
            {
                lock (_seen)
                {
                    return [.. _seen];
                }
            }
        }

        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            lock (_seen)
            {
                _seen.Add((request.ToolName, request.Effect, request.TenantId));
            }

            return new(answer);
        }
    }

    // The store the host registers: it counts the searches that reach it, can hang or fail them, and keeps the
    // files in MAF's own in-memory store.
    private sealed class ProbeFileStore : AgentFileStore
    {
        private readonly InMemoryAgentFileStore _inner = new();
        private readonly List<string> _directories = [];
        private int _searches;

        public bool Hang { get; init; }

        public Exception? Failure { get; init; }

        public int Searches => Volatile.Read(ref _searches);

        public IReadOnlyList<string> SearchedDirectories
        {
            get
            {
                lock (_directories)
                {
                    return [.. _directories];
                }
            }
        }

        public TaskCompletionSource SearchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SearchCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _searches);

            lock (_directories)
            {
                _directories.Add(directory);
            }

            SearchStarted.TrySetResult();

            if (Failure is not null)
            {
                throw Failure;
            }

            if (Hang)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated
                }
                catch (OperationCanceledException)
                {
                    SearchCancelled.TrySetResult();
                    throw;
                }
            }

            return await _inner.SearchAsync(directory, regexPattern, globPattern, recursive, cancellationToken);
        }

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(path, content, cancellationToken);

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(path, cancellationToken);

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(path, cancellationToken);

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => _inner.FileExistsAsync(path, cancellationToken);

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => _inner.ListChildrenAsync(directory, cancellationToken);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => _inner.CreateDirectoryAsync(path, cancellationToken);
    }
}
