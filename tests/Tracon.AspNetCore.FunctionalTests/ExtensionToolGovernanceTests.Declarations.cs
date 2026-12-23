using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A <c>DescribeTool</c> declaration that no tool of the agent's extensions matches is reported once per compiled
/// agent, after its first completed run. A declaration is matched by name, so a misspelled one leaves the
/// real tool with the defaults: an external effect and no approval.
/// </summary>
public sealed partial class ExtensionToolGovernanceTests
{
    private const string Misspelled = "cancel_ordr";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_declaration_that_matches_no_tool_is_warned_once_for_the_agent(bool harness)
    {
        var probe = new Probe("cancel_order");

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(Misspelled, new ExtensionToolOptions { RequiresApproval = true });
            },
            definition: Definition() with { Harness = harness ? new HarnessSettings() : null });

        await RunAsync(host);

        var warning = UnmatchedWarnings(host).ShouldHaveSingleItem();
        warning.ShouldContain($"'{Misspelled}' (extension 'probe')", Case.Sensitive);
        warning.ShouldContain("'cancel_order'", Case.Sensitive);
        warning.ShouldContain(AgentName, Case.Sensitive);

        for (var run = 0; run < 9; run++)
        {
            await RunAsync(host);
        }

        UnmatchedWarnings(host).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_declaration_that_matches_its_tool_is_not_warned(bool harness)
    {
        var probe = new Probe("cancel_order");

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
            },
            definition: Definition() with { Harness = harness ? new HarnessSettings() : null });

        await RunAsync(host);
        await RunAsync(host);

        UnmatchedWarnings(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_tool_that_a_later_turn_of_the_first_run_offers_is_not_warned()
    {
        var probe = new Probe("cancel_order");
        var turns = 0;

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).RespondsWith("not yet").RespondsWith("DONE"),
            context =>
            {
                AddContextProvider(context, new ConditionalToolProvider(() => Interlocked.Increment(ref turns) > 1 ? probe.Tool : null));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
            },
            definition: Definition() with
            {
                Harness = new HarnessSettings
                {
                    Loop = new LoopSettings
                    {
                        Criteria = [new LoopCriterion { Kind = "completionMarker", Marker = "DONE" }],
                        MaxIterations = 3,
                    },
                },
            });

        await RunAsync(host);

        turns.ShouldBe(2);
        UnmatchedWarnings(host).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_tool_that_only_a_later_run_offers_is_warned_once_and_still_runs_as_declared()
    {
        var probe = new Probe("cancel_order");
        var turns = 0;
        var model = new FakeModelProvider(ProviderName).RespondsWith("nothing to do").CallsTool(probe.Name).EchoesLastToolResult();

        await using var host = await StartAsync(
            model,
            context =>
            {
                AddContextProvider(context, new ConditionalToolProvider(() => Interlocked.Increment(ref turns) > 1 ? probe.Tool : null));
                context.DescribeTool(probe.Name, new ExtensionToolOptions { RequiresApproval = true });
            },
            configureTracon: static builder => builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20)));

        await RunAsync(host);
        UnmatchedWarnings(host).ShouldHaveSingleItem();

        var runId = await QueueAsync(host, "s-late");

        (await host.WaitForRunStatusAsync(runId, "AwaitingApproval")).ShouldBe("AwaitingApproval");
        probe.Calls.ShouldBe(0);
        UnmatchedWarnings(host).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_run_that_fails_is_not_warned_and_the_next_completed_one_is()
    {
        var probe = new Probe("cancel_order");
        var calls = new StrongBox<int>();

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(Misspelled, new ExtensionToolOptions());
                context.UseChatClient(ChatClientSlot.ModelCall, inner => new FirstCallChatClient(
                    inner, calls, static _ => throw new InvalidOperationException("The first model call fails.")));
            });

        (await RunAsync(host, expectSuccess: false)).ShouldContain("event: error");
        UnmatchedWarnings(host).ShouldBeEmpty();

        await RunAsync(host);

        UnmatchedWarnings(host).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_canceled_run_is_not_warned_and_the_next_completed_one_is()
    {
        var probe = new Probe("cancel_order");
        var calls = new StrongBox<int>();
        using var caller = new CancellationTokenSource();

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(Misspelled, new ExtensionToolOptions());
                context.UseChatClient(ChatClientSlot.ModelCall, inner => new FirstCallChatClient(inner, calls, token =>
                {
                    caller.Cancel();
                    token.ThrowIfCancellationRequested();
                }));
            });

        // A run that does not stream, resolved from the catalog as a host does it.
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>().ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await agent.RunAsync("go", await agent.CreateSessionAsync(), cancellationToken: caller.Token));
        UnmatchedWarnings(host).ShouldBeEmpty();

        await agent.RunAsync("go", await agent.CreateSessionAsync());

        UnmatchedWarnings(host).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Two_first_runs_at_the_same_time_warn_once()
    {
        var probe = new Probe("cancel_order");
        var both = new Rendezvous(2);

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(Misspelled, new ExtensionToolOptions());
                context.UseChatClient(ChatClientSlot.ModelCall, inner => new RendezvousChatClient(inner, both));
            });

        await Task.WhenAll(RunAsync(host), RunAsync(host));

        UnmatchedWarnings(host).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_run_with_parameter_values_compiles_the_agent_again_and_warns_on_every_run()
    {
        var probe = new Probe("cancel_order");

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool(Misspelled, new ExtensionToolOptions());
            },
            definition: Definition() with
            {
                Instructions = "Write in a {{tone}} tone.",
                Parameters = [new AgentParameter { Name = "tone", Kind = AgentParameterKind.Text, Required = true }],
            });

        foreach (var tone in new[] { "formal", "casual", "plain" })
        {
            using var response = await host.Client.PostAsJsonAsync(
                RunUri,
                new AgentRunRequest { Message = "go", Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["tone"] = tone } });
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }

        UnmatchedWarnings(host).Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_declaration_for_a_tool_registered_in_code_is_warned()
    {
        var probe = new Probe("probe_tool");

        await using var host = await StartAsync(
            new FakeModelProvider(ProviderName).EchoesUserMessage(),
            context =>
            {
                AddContextProvider(context, new ToolProvider(probe.Tool));
                context.DescribeTool("lookup", new ExtensionToolOptions { RequiresApproval = true });
            },
            definition: Definition() with { ToolNames = ["lookup"] },
            configureTracon: static builder => builder.AddTool(AIFunctionFactory.Create(static () => "found", "lookup")));

        await RunAsync(host);

        // A declaration does not apply to a registered tool, so this one protects nothing.
        UnmatchedWarnings(host).ShouldHaveSingleItem().ShouldContain("'lookup' (extension 'probe')", Case.Sensitive);
    }

    private static List<string> UnmatchedWarnings(TraconTestHost host)
        => [.. host.Logs.Entries.Where(static entry => entry.StartsWith("Warning Tracon", StringComparison.Ordinal)
            && entry.Contains("DescribeTool", StringComparison.Ordinal))];

    /// <summary>Offers the tool the delegate returns at each call of the provider, or none.</summary>
    private sealed class ConditionalToolProvider(Func<AITool?> tool) : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(tool() is { } offered ? new AIContext { Tools = [offered] } : new AIContext());
    }

    /// <summary>Runs <paramref name="first"/> before the first model call of the agent only.</summary>
    private sealed class FirstCallChatClient(IChatClient innerClient, StrongBox<int> calls, Action<CancellationToken> first)
        : DelegatingChatClient(innerClient)
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Before(cancellationToken);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Before(cancellationToken);
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }

        private void Before(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls.Value) == 1)
            {
                first(cancellationToken);
            }
        }
    }

    /// <summary>Completes for every caller once <paramref name="parties"/> callers have arrived.</summary>
    private sealed class Rendezvous(int parties)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= parties)
            {
                _all.TrySetResult();
            }

            return _all.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class RendezvousChatClient(IChatClient innerClient, Rendezvous rendezvous) : DelegatingChatClient(innerClient)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await rendezvous.ArriveAsync().ConfigureAwait(false);
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await rendezvous.ArriveAsync().ConfigureAwait(false);

            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }
        }
    }
}
