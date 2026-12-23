using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A conversation of an agent that compacts its context: every new turn reaches the model, an approval's answer reaches the
/// tool it answers, and each tool result is sent behind its call.
/// </summary>
/// <remarks>
/// The framework's compaction keeps an index of the conversation and takes a turn for one it has already seen when the last
/// message equals the one it saw last. It compares an approval's answer by type alone, and a context provider can add the
/// same text to every turn, so the model, or the tool-call loop, got the turn before in place of the new one.
/// </remarks>
public sealed class CompactedConversationTests
{
    private static readonly Uri RunUri = new("/tracon/api/agents/clerk/run", UriKind.Relative);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Each_approval_of_a_row_runs_its_tool_and_the_model_sees_whole_calls(bool harness, bool compaction, bool sqlite)
    {
        using var database = new TempSqliteDatabase("compacted-approval");
        var calls = new List<string>();
        var provider = new FakeModelProvider("clerk-model")
            .CallsTool("cancel_order", new { orderId = "ORD-1" })
            .CallsTool("cancel_order", new { orderId = "ORD-2" })
            .CallsTool("cancel_order", new { orderId = "ORD-3" })
            .RespondsWith("All three are canceled.", "You are welcome.");
        await using var host = await StartAsync(provider, calls, harness, compaction, sqlite ? database.ConnectionString : null);

        var request = await PendingAsync(await RunAsync(host, new AgentRunRequest { Message = "Cancel three orders.", SessionId = "s" }));

        for (var index = 1; index <= 3; index++)
        {
            var stream = await RunAsync(host, new AgentRunRequest
            {
                SessionId = "s",
                Approvals = [new ToolApprovalDecision { RequestId = request, Approved = true }],
            });

            stream.Contains("event: error", StringComparison.Ordinal).ShouldBeFalse(stream);
            calls.ShouldBe(Enumerable.Range(1, index).Select(static order => $"ORD-{order}"));

            if (index < 3)
            {
                request = await PendingAsync(stream);
            }
        }

        (await RunAsync(host, new AgentRunRequest { Message = "Thanks.", SessionId = "s" })).ShouldContain("You are welcome.");

        provider.Requests.Count.ShouldBe(5);
        ShouldHoldWholeCalls(provider);

        for (var index = 0; index < provider.Requests.Count; index++)
        {
            var answered = provider.Requests[index].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().ToList();

            answered.Count.ShouldBe(Math.Min(index, 3), $"request {index} holds every result so far");
        }
    }

    [Theory]
    [InlineData(false, CompactionStrategyKind.SlidingWindow)]
    [InlineData(false, CompactionStrategyKind.Truncation)]
    [InlineData(false, CompactionStrategyKind.ToolResult)]
    [InlineData(true, CompactionStrategyKind.SlidingWindow)]
    [InlineData(true, CompactionStrategyKind.Truncation)]
    [InlineData(true, CompactionStrategyKind.ToolResult)]
    public async Task A_compaction_that_drops_messages_never_parts_a_result_from_its_call(bool harness, CompactionStrategyKind strategy)
    {
        var calls = new List<string>();
        var provider = new FakeModelProvider("clerk-model")
            .CallsTool("cancel_order", new { orderId = "ORD-1" })
            .CallsTool("cancel_order", new { orderId = "ORD-2" })
            .CallsTool("cancel_order", new { orderId = "ORD-3" })
            .RespondsWith("All three are canceled.", "You are welcome.");
        await using var host = await StartAsync(
            provider,
            calls,
            harness,
            compaction: true,
            sqlite: null,
            settings: new CompactionSettings { Strategy = strategy, TriggerMessages = 2, MinimumPreservedTurns = 1, MinimumPreservedGroups = 1 });

        var request = await PendingAsync(await RunAsync(host, new AgentRunRequest { Message = "Cancel three orders.", SessionId = "s" }));

        for (var index = 1; index <= 3; index++)
        {
            var stream = await RunAsync(host, new AgentRunRequest
            {
                SessionId = "s",
                Approvals = [new ToolApprovalDecision { RequestId = request, Approved = true }],
            });

            stream.Contains("event: error", StringComparison.Ordinal).ShouldBeFalse(stream);
            calls.ShouldBe(Enumerable.Range(1, index).Select(static order => $"ORD-{order}"));

            if (index < 3)
            {
                request = await PendingAsync(stream);
            }
        }

        await RunAsync(host, new AgentRunRequest { Message = "Thanks.", SessionId = "s" });

        ShouldHoldWholeCalls(provider);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_turn_whose_added_context_did_not_change_still_reaches_the_model(bool harness, bool textSearch)
    {
        // A harness adds the current todo list to every turn; a text search adds what it found, the same twice here.
        var provider = new FakeModelProvider("clerk-model").RespondsWith("First answer.", "Second answer.", "Third answer.");
        await using var host = await StartAsync(provider, [], harness, compaction: true, sqlite: null, textSearch);

#pragma warning disable MAAI001 // The file store is marked experimental.
        await host.Services.GetRequiredService<AgentFileStore>().WriteAsync("default/clerk/invoice.txt", "Invoice FILE-7841 was paid.");
#pragma warning restore MAAI001

        string[] questions = ["Was invoice FILE-7841 paid?", "Tell me about invoice FILE-7841.", "And invoice FILE-7841 again?"];

        foreach (var question in questions)
        {
            await RunAsync(host, new AgentRunRequest { Message = question, SessionId = "s" });
        }

        provider.Requests.Count.ShouldBe(3);

        for (var index = 0; index < 3; index++)
        {
            var sent = provider.Requests[index].Messages.Select(static message => message.Text).ToList();

            sent.Where(text => questions.Contains(text, StringComparer.Ordinal)).ShouldBe(questions.Take(index + 1), $"request {index}");
            sent.Any(static text => text.Contains("was paid", StringComparison.Ordinal)).ShouldBe(textSearch);
        }
    }

    /// <summary>Every request holds the same calls and results, in the same order.</summary>
    private static void ShouldHoldWholeCalls(FakeModelProvider provider)
    {
        var sent = string.Join('\n', provider.Requests.Select(static (request, at) => $"request {at}: " + string.Join(" | ", request.Messages.Select(Describe))));

        foreach (var request in provider.Requests)
        {
            var contents = request.Messages.SelectMany(static message => message.Contents).ToList();

            contents.OfType<FunctionResultContent>().Select(static result => result.CallId)
                .ShouldBe(contents.OfType<FunctionCallContent>().Select(static call => call.CallId), $"a result without its call, or a call without its result\n{sent}");
        }
    }

    private static string Describe(ChatMessage message)
        => message.Role + ":" + string.Join('+', message.Contents.Select(static content => content switch
        {
            TextContent text => text.Text,
            FunctionCallContent call => "call " + call.Arguments?["orderId"],
            FunctionResultContent result => "result " + result.Result,
            _ => content.GetType().Name,
        }));

    private static Task<TraconTestHost> StartAsync(FakeModelProvider provider, List<string> calls, bool harness, bool compaction, string? sqlite, bool textSearch = false, CompactionSettings? settings = null)
        => TraconTestHost.StartAsync(builder =>
        {
            builder
                .AddModelProvider(provider)
                .AddTool(
                    (Func<string, string>)(orderId =>
                    {
                        calls.Add(orderId);

                        return $"{orderId} canceled.";
                    }),
                    name: "cancel_order",
                    description: "Cancels an order.",
                    configure: static options => options.RequiresApproval = true)
                .AddAgent(new AgentDefinition
                {
                    Name = "clerk",
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = "clerk-model", Model = "clerk-1" },
                    ToolNames = ["cancel_order"],
                    // With the search, its message is the last one: the todo list would hide what is tested.
                    Harness = harness ? new HarnessSettings { DisableTodoProvider = textSearch } : null,
                    Memory = textSearch ? new MemorySettings { EnableTextSearch = true, TextSearchTime = TextSearchTime.BeforeEachTurn } : null,

                    // The trigger is far away unless a test says otherwise: what is tested is the conversation the
                    // compaction hands on, not what it drops.
                    Compaction = compaction
                        ? settings ?? new CompactionSettings { Strategy = CompactionStrategyKind.SlidingWindow, TriggerMessages = 200, MinimumPreservedTurns = 50 }
                        : null,
                    Origin = AgentDefinitionOrigin.Code,
                });

            if (sqlite is not null)
            {
                builder.UseSqlite(sqlite);
            }
        });

    private static async Task<string> RunAsync(TraconTestHost host, AgentRunRequest request)
    {
        using var response = await host.Client.PostAsJsonAsync(RunUri, request);
        var stream = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, stream);

        return stream;
    }

    private static async Task<string> PendingAsync(string stream)
    {
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stream));
        var frames = await SseReader.ReadAllAsync(body);
        var approvals = frames.SingleOrDefault(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal))
            ?? throw new ShouldAssertException("The run asked for no approval: " + stream);

        return JsonDocument.Parse(approvals.Data).RootElement[0].GetProperty("requestId").GetString().ShouldNotBeNull();
    }
}
