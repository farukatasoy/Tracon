using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
// Same rationale as ToolGovernanceEndpointTests.cs: the package's
// Tracon.Testing.TraconTestHost and this project's own TraconTestHost
// share the same name; a blanket `using Tracon.Testing;` would produce CS0104.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The turn that answers a pending approval runs the approved tool and
/// completes, in a harness agent as in a plain one.
/// </summary>
/// <remarks>
/// <c>HarnessDefaultsTests.A_tool_that_requires_approval_waits_in_a_harness_agent</c>
/// covers only the first turn. The second turn failed in every harness agent
/// with <c>InvalidOperationException</c> from MEAI's
/// <c>FunctionInvokingChatClient</c>: "ToolApprovalRequestContent found with
/// FunctionCall.CallId(s) … that have no matching ToolApprovalResponseContent".
/// </remarks>
public sealed class HarnessApprovalContinuationTests
{
    private const string AgentName = "harness-approval";

    private static readonly Uri RunUri = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approved_tool_runs_and_the_harness_turn_completes(bool harness)
    {
        var calls = 0;
        await using var host = await StartAsync(harness, () => Interlocked.Increment(ref calls));

        var sessionId = $"harness-approval-{harness}";

        using var pending = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { Message = "cancel the order", SessionId = sessionId });

        pending.StatusCode.ShouldBe(HttpStatusCode.OK);
        var requestId = await ReadApprovalRequestIdAsync(pending);
        calls.ShouldBe(0);

        using var answered = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest
            {
                SessionId = sessionId,
                Approvals = [new ToolApprovalDecision { RequestId = requestId, Approved = true }],
            });

        answered.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await answered.Content.ReadAsStringAsync();

        body.ShouldContain("ORD-7 canceled.");
        body.ShouldNotContain("event: error");
        calls.ShouldBe(1);
    }

    /// <summary>The non-streaming path the queued approval resume takes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approved_or_rejected_tool_completes_a_buffered_harness_turn(bool approved)
    {
        var calls = 0;
        await using var host = await StartAsync(harness: true, () => Interlocked.Increment(ref calls));

        var catalog = host.Services.GetRequiredService<IAgentCatalog>();
        var agent = (await catalog.ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var session = await agent.CreateSessionAsync();

        var first = await agent.RunAsync([new ChatMessage(ChatRole.User, "Cancel ORD-7.")], session);
        var request = first.Messages.SelectMany(static message => message.Contents)
            .OfType<ToolApprovalRequestContent>()
            .ShouldHaveSingleItem();

        var second = await agent.RunAsync([new ChatMessage(ChatRole.User, [request.CreateResponse(approved)])], session);

        calls.ShouldBe(approved ? 1 : 0);
        second.Messages.SelectMany(static message => message.Contents)
            .OfType<ToolApprovalRequestContent>()
            .ShouldBeEmpty();
    }

    /// <summary>
    /// In a harness agent, a pre-check-refused call in an abandoned approval batch already has its refusal result in the
    /// session history; it must not reappear as pending, and a later decision on it must be refused with 409 Conflict.
    /// </summary>
    [Fact]
    public async Task A_refused_call_in_an_abandoned_harness_batch_stays_answered_and_refuses_later_decisions()
    {
        var deniedCalls = 0;
        var waitingCalls = 0;
        await using var host = await TraconTestHost.StartAsync(builder =>
        {
            builder.Services.AddSingleton<IToolAuthorizationHandler>(new DenyNamedToolHandler("denied_tool"));
            builder
                .AddModelProvider(new FakeModelProvider("harness-batch-model")
                    .CallsTools(("denied_tool", new { id = "1" }), ("waiting_tool", new { id = "2" }))
                    .RespondsWith("Abandoning the batch.")
                    .EchoesLastToolResult())
                .AddTool(
                    (Func<string, string>)(id =>
                    {
                        Interlocked.Increment(ref deniedCalls);
                        return $"denied {id}";
                    }),
                    name: "denied_tool",
                    description: "Denied by authorization.",
                    configure: static options => options.RequiresApproval = true)
                .AddTool(
                    (Func<string, string>)(id =>
                    {
                        Interlocked.Increment(ref waitingCalls);
                        return $"waiting {id}";
                    }),
                    name: "waiting_tool",
                    description: "Waits for approval.",
                    configure: static options => options.RequiresApproval = true)
                .AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = "harness-batch-model", Model = "harness-batch-1" },
                    ToolNames = ["denied_tool", "waiting_tool"],
                    Harness = new HarnessSettings(),
                });
        });

        const string sessionId = "harness-abandoned-refused-batch";

        // First turn: denied_tool is refused by the pre-check (and produces its refusal result), while waiting_tool pauses.
        using var first = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { Message = "run both", SessionId = sessionId });
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        _ = await first.Content.ReadAsStringAsync();

        // Find the refused request id from the session history (its call already has a FunctionResultContent).
        var catalog = host.Services.GetRequiredService<IAgentCatalog>();
        var agent = (await catalog.ResolveAsync(AgentName, cancellationToken: CancellationToken.None)).ShouldNotBeNull();
        var sessions = host.Services.GetRequiredService<AgentSessionManager>();
        var historyProvider = host.Services.GetRequiredService<Microsoft.Agents.AI.ChatHistoryProvider>();
        var session = await sessions.GetOrCreateSessionAsync(agent, sessionId);
        var history = await ChatHistoryReader.ReadAsync(agent, session, historyProvider, CancellationToken.None);
        var refusedRequest = history
            .SelectMany(static m => m.Contents)
            .OfType<ToolApprovalRequestContent>()
            .First(static r => r.ToolCall is FunctionCallContent { Name: "denied_tool" });

        // Abandon the batch with a plain user message.
        using var abandon = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { Message = "never mind", SessionId = sessionId });
        abandon.StatusCode.ShouldBe(HttpStatusCode.OK);
        _ = await abandon.Content.ReadAsStringAsync();

        // Session detail pending list must not resurrect the refused request.
        using var sessionDetail = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/{sessionId}", UriKind.Relative));
        sessionDetail.StatusCode.ShouldBe(HttpStatusCode.OK);
        var detail = (await sessionDetail.Content.ReadFromJsonAsync<SessionDetailResponse>()).ShouldNotBeNull();
        (detail.PendingRequestIds ?? []).ShouldNotContain(id => string.Equals(id, refusedRequest.RequestId, StringComparison.Ordinal));

        // Sending an approval decision for the refused request must be rejected with 409 Conflict.
        using var decision = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest
            {
                SessionId = sessionId,
                Approvals = [new ToolApprovalDecision { RequestId = refusedRequest.RequestId, Approved = true, Remember = true }],
            });
        decision.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        deniedCalls.ShouldBe(0);
    }

    private sealed class DenyNamedToolHandler(string deniedToolName) : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(string.Equals(request.ToolName, deniedToolName, StringComparison.Ordinal)
                ? ToolAuthorizationResult.Deny("Not authorized.")
                : ToolAuthorizationResult.Allow());
    }

    /// <param name="harness">Whether the agent is a harness agent.</param>
    /// <param name="onCall">Runs when the approved tool does.</param>
    private static Task<TraconTestHost> StartAsync(bool harness, Action onCall)
        => TraconTestHost.StartAsync(builder => builder
            .AddModelProvider(new FakeModelProvider("harness-approval-model")
                .CallsTool("cancel_order", new { orderId = "ORD-7" })
                .EchoesLastToolResult())
            .AddTool(
                (Func<string, string>)(orderId =>
                {
                    onCall();
                    return $"{orderId} canceled.";
                }),
                name: "cancel_order",
                description: "Cancels an order.",
                configure: static options => options.RequiresApproval = true)
            .AddAgent(new AgentDefinition
            {
                Name = AgentName,
                Instructions = "Give a short answer.",
                Model = new ModelBinding { Provider = "harness-approval-model", Model = "harness-approval-1" },
                ToolNames = ["cancel_order"],
                Harness = harness ? new HarnessSettings() : null,
            }));

    private static async Task<string> ReadApprovalRequestIdAsync(HttpResponseMessage response)
    {
        await foreach (var frame in SseReader.ReadAsync(await response.Content.ReadAsStreamAsync()))
        {
            if (string.Equals(frame.Event, "approvals", StringComparison.Ordinal))
            {
                return System.Text.Json.JsonDocument.Parse(frame.Data)
                    .RootElement.EnumerateArray()
                    .Select(static request => request.GetProperty("requestId").GetString())
                    .First()
                    .ShouldNotBeNull();
            }
        }

        throw new ShouldAssertException("The run did not return a pending approval request.");
    }
}
