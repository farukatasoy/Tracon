using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The span tree of an agent run, seen by a listener on every source the way an exporter that adds every source sees it:
/// one agent span under the run, one <c>chat</c> span for each model call under the agent, and nothing else that claims to
/// be either.
/// </summary>
/// <remarks>
/// <para>
/// The run trace the store keeps is read from one source and sees the spans only when they stop, so it cannot tell what
/// an exporter that listens to the whole process sees. These cases drive the real OpenAI client against a local server
/// that answers a tool call and then an answer (two model calls), over the two ways in: the HTTP run endpoint (streamed and
/// in one response) and the catalog (<c>ResolveAsync</c> then <c>RunAsync</c> or <c>RunStreamingAsync</c>).
/// </para>
/// <para>
/// 🚨 The agent span is not made by Tracon's code. The framework's agent telemetry builds it from the telemetry client
/// of a model call: the span starts as <c>chat {model}</c> with no tag, and the framework renames it
/// (<see cref="Activity.DisplayName"/>) and writes the <c>gen_ai.operation.name</c> and <c>gen_ai.agent.*</c> tags while
/// the call runs. <see cref="Activity.OperationName"/> cannot be changed once a span exists, so a reader that takes the name
/// from it, or copies a span when it starts, sees a second <c>chat</c> span and no agent span. A reader that takes the name
/// from <see cref="Activity.DisplayName"/> when the span stops (every OpenTelemetry exporter does) sees the right tree.
/// The case that pins this is there so the day the framework names the span at its start the claim is changed on purpose.
/// </para>
/// </remarks>
public sealed class AgentSpanTreeAllSourcesTests
{
    private const string AgentName = "all-sources-agent";
    private const string ModelName = "probe-1";
    private const string Operation = "gen_ai.operation.name";

    public static TheoryData<string> Paths() => ["http-buffered", "http-streamed", "catalog-run", "catalog-stream"];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task The_run_has_one_agent_span_and_one_chat_span_for_each_model_call_and_every_one_comes_from_the_tracon_source(string path)
    {
        using var spans = new AllSources();
        await using var server = await NewServerAsync();
        await using var host = await StartAsync(server, observability: true);

        await RunAsync(host, path);

        var tree = await spans.TreeAsync(expectedModelCalls: 2);
        var dump = tree.Dump();

        // The model was called twice (a tool call, then the answer): the tree has two chat spans, not three or four.
        server.Bodies.Count.ShouldBe(2, dump);

        var run = tree.Single(TraconDiagnostics.RunActivityName, dump);
        var agent = tree.WithOperation("invoke_agent").ShouldHaveSingleItem(dump);
        var chats = tree.WithOperation("chat");
        var tool = tree.WithOperation("execute_tool").ShouldHaveSingleItem(dump);

        agent.DisplayName.ShouldBe($"invoke_agent {AgentName}({AgentName})", dump);
        agent.GetTagItem("gen_ai.agent.name").ShouldBe(AgentName, dump);
        agent.Parent.ShouldBe(run, dump);
        agent.Kind.ShouldBe(ActivityKind.Client, dump);

        chats.Count.ShouldBe(server.Bodies.Count, dump);
        chats.ShouldAllBe(
            chat => ReferenceEquals(chat.Parent, agent) && chat.Kind == ActivityKind.Client && string.Equals(chat.DisplayName, $"chat {ModelName}", StringComparison.Ordinal),
            dump);
        tool.Parent.ShouldBe(agent, dump);

        // Each model call is one request on the wire, under its own chat span.
        var requests = tree.Spans
            .Where(static span => string.Equals(span.OperationName, "System.Net.Http.HttpRequestOut", StringComparison.Ordinal))
            .ToList();

        requests.Count.ShouldBe(server.Bodies.Count, dump);
        requests.ShouldAllBe(request => chats.Any(chat => ReferenceEquals(request.Parent, chat)), dump);

        // Only the Tracon source writes spans that say they are an agent invocation or a model call: no second source (a provider
        // SDK, the HTTP client) adds a span of that kind, so there is nothing for a host to switch off.
        tree.Spans.Where(static span => span.GetTagItem(Operation) is "chat" or "invoke_agent" or "execute_tool")
            .ShouldAllBe(static span => string.Equals(span.Source.Name, TraconDiagnostics.ActivitySourceName, StringComparison.Ordinal), dump);

        run.Source.Name.ShouldBe(TraconDiagnostics.ActivitySourceName, dump);
    }

    [Fact]
    public async Task The_agent_span_starts_as_a_chat_span_with_no_tag_and_is_renamed_while_the_call_runs()
    {
        // Pins what the framework does, not what Tracon does: see the remarks of the class. A reader that takes
        // Activity.OperationName, or a snapshot taken when the span starts, sees "chat probe-1" and no gen_ai.agent.* tag.
        using var spans = new AllSources();
        await using var server = await NewServerAsync();
        await using var host = await StartAsync(server, observability: true);

        await RunAsync(host, "catalog-run");

        var tree = await spans.TreeAsync(expectedModelCalls: 2);
        var dump = tree.Dump();
        var agent = tree.WithOperation("invoke_agent").ShouldHaveSingleItem(dump);

        agent.OperationName.ShouldBe($"chat {ModelName}", dump);
        agent.DisplayName.ShouldStartWith("invoke_agent ", Case.Sensitive, dump);

        var atStart = spans.StartedAs(agent);

        atStart.DisplayName.ShouldBe($"chat {ModelName}", dump);
        atStart.TagCount.ShouldBe(0, dump);
    }

    [Fact]
    public async Task With_observability_off_a_run_has_no_agent_span_and_still_one_chat_span_for_each_model_call()
    {
        using var spans = new AllSources();
        await using var server = await NewServerAsync();
        await using var host = await StartAsync(server, observability: false);

        await RunAsync(host, "catalog-run");

        var tree = await spans.TreeAsync(expectedModelCalls: 2, expectAgentSpan: false);
        var dump = tree.Dump();

        tree.WithOperation("invoke_agent").ShouldBeEmpty(dump);
        tree.WithOperation("chat").Count.ShouldBe(server.Bodies.Count, dump);
    }

    private static async Task<ScriptedChatCompletionsServer> NewServerAsync()
    {
        var server = await ScriptedChatCompletionsServer.StartAsync();

        // Two model calls: the first asks for the tool, the second answers.
        server.ThenCalls("lookup", "{\"key\":\"k1\"}").ThenAnswers("found it");

        return server;
    }

    private static Task<TraconTestHost> StartAsync(ScriptedChatCompletionsServer server, bool observability)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseOpenAICompatible("probe-openai", options =>
                {
                    options.Endpoint = server.BaseAddress;
                    options.MaxRetries = 0;
                });
                builder.AddTool(
                    (Func<string, string>)(static key => $"value of {key}"),
                    name: "lookup",
                    description: "Looks a value up.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = "probe-openai", Model = ModelName },
                    ToolNames = ["lookup"],
                    Origin = AgentDefinitionOrigin.Code,
                });
            },
            configureServices: services => services.Configure<TraconOptions>(options => options.Observability.Enabled = observability));

    private static async Task RunAsync(TraconTestHost host, string path)
    {
        if (path.StartsWith("http", StringComparison.Ordinal))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
            {
                Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }),
            };

            // Without an idempotency key the run streams; with one it answers in a single response.
            if (string.Equals(path, "http-buffered", StringComparison.Ordinal))
            {
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            }

            using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

            response.EnsureSuccessStatusCode();
            _ = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            return;
        }

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        if (string.Equals(path, "catalog-run", StringComparison.Ordinal))
        {
            _ = await agent.RunAsync("hello", cancellationToken: TestContext.Current.CancellationToken);

            return;
        }

        await foreach (var update in agent.RunStreamingAsync("hello", cancellationToken: TestContext.Current.CancellationToken))
        {
            _ = update;
        }
    }

    /// <summary>What a span looked like when it started.</summary>
    private sealed record StartedSpan(string DisplayName, int TagCount);

    /// <summary>The spans of one run, as a listener on every source saw them stop.</summary>
    private sealed class Tree(IReadOnlyList<Activity> spans)
    {
        public IReadOnlyList<Activity> Spans { get; } = spans;

        public Activity Single(string name, string dump)
            => Spans.Where(span => string.Equals(span.OperationName, name, StringComparison.Ordinal)).ShouldHaveSingleItem(dump);

        public IReadOnlyList<Activity> WithOperation(string operation)
            => [.. Spans.Where(span => string.Equals(span.GetTagItem(Operation) as string, operation, StringComparison.Ordinal))];

        public string Dump()
        {
            var text = new StringBuilder("\nspans of the run (name | display name | source | kind | parent | gen_ai.operation.name):\n");

            foreach (var span in Spans)
            {
                text.Append(CultureInfo.InvariantCulture, $"  {span.OperationName} | {span.DisplayName} | {span.Source.Name} | {span.Kind} | {span.Parent?.DisplayName ?? "-"} | {span.GetTagItem(Operation)}\n");
            }

            return text.ToString();
        }
    }

    /// <summary>A listener on every source, as an exporter that adds every source is.</summary>
    private sealed class AllSources : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _ended = new();
        private readonly ConcurrentDictionary<string, StartedSpan> _started = new(StringComparer.Ordinal);
        private readonly ActivityListener _listener;

        public AllSources()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = static _ => true,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => _started[activity.SpanId.ToString()] = new StartedSpan(activity.DisplayName, activity.TagObjects.Count()),
                ActivityStopped = _ended.Enqueue,
            };

            ActivitySource.AddActivityListener(_listener);
        }

        public StartedSpan StartedAs(Activity span) => _started[span.SpanId.ToString()];

        /// <summary>Waits until the run's spans have all stopped and returns them.</summary>
        /// <param name="expectedModelCalls">How many model calls the run made: each one is a chat span and a request.</param>
        /// <param name="expectAgentSpan">Whether the run has an agent span to wait for.</param>
        /// <returns>The spans of the run, in the order they started.</returns>
        public async Task<Tree> TreeAsync(int expectedModelCalls, bool expectAgentSpan = true)
        {
            // The spans of other tests are in the same listener: the run is found by the name of its agent, and its spans by its trace.
            var tree = await WaitUntil.ValueAsync(
                () => Task.FromResult(Collect()),
                candidate => candidate is not null
                    && (!expectAgentSpan || candidate.WithOperation("invoke_agent").Count == 1)
                    && candidate.WithOperation("chat").Count >= expectedModelCalls
                    && candidate.Spans.Count(static span => string.Equals(span.OperationName, "System.Net.Http.HttpRequestOut", StringComparison.Ordinal)) >= expectedModelCalls,
                "the spans of the run to stop");

            return tree ?? throw new InvalidOperationException("The run left no span.");
        }

        public void Dispose() => _listener.Dispose();

        private Tree? Collect()
        {
            var snapshot = _ended.ToArray();
            var run = snapshot.FirstOrDefault(static span =>
                string.Equals(span.OperationName, TraconDiagnostics.RunActivityName, StringComparison.Ordinal)
                && string.Equals(span.GetTagItem(TraconDiagnostics.Tags.AgentName) as string, AgentName, StringComparison.Ordinal));

            if (run is null)
            {
                return null;
            }

            // The Kestrel server of the fake model provider lives in this process and joins the trace through the request's header:
            // its spans are the provider's, not the run's.
            return new Tree([.. snapshot
                .Where(span => span.TraceId == run.TraceId && !string.Equals(span.Source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal))
                .OrderBy(static span => span.StartTimeUtc)]);
        }
    }
}
