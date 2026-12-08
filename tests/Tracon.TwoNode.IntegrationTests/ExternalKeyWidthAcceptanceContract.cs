using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.TwoNode.IntegrationTests.Infrastructure;

namespace Tracon.TwoNode.IntegrationTests;

/// <summary>
/// An approval whose id is longer than 200 characters waits, is decided and continues its run, on a real database server:
/// the id of an agent's approval and the id of a workflow's request, both handed back to Microsoft Agent Framework.
/// </summary>
/// <remarks>
/// <para>
/// The id of an approval is <c>ficc_</c> and the call id the model provider chose; the id of a workflow request carries
/// the port of the agent's host, which is the agent's name and 43 more characters. SQL Server held both in 200 characters
/// and refused a longer one: the approval of a queued run was lost and the run failed, and the request of a workflow was
/// missing from the inbox and never expired. Neither id can be shortened, because the framework finds the waiting call by
/// it when the decision comes back. The columns are 400 wide now; these scenarios cross the job, the store, the HTTP
/// decision and the resume on the real server, which no store contract does.
/// </para>
/// </remarks>
public abstract class ExternalKeyWidthAcceptanceContract
{
    private const string Tool = "cancel_order";

    private const string Provider = "long-call";

    /// <summary>A call id of 290 characters: the approval's id is 295.</summary>
    private static readonly string LongCallId = "call_" + new string('c', 285);

    /// <summary>An agent name of 190 characters: the port of its host is 233, the request id over 240.</summary>
    private static readonly string LongAgentName = "agent-" + new string('a', 184);

    private static Uri Api(string path) => new($"/tracon/api/{path}", UriKind.Relative);

    /// <summary>Gets a schema no other test uses, on the class's server.</summary>
    /// <returns>The database the host connects to.</returns>
    protected abstract TwoNodeDatabase NewDatabase();

    /// <summary>
    /// Gets the longest id the server's store holds; <see langword="null"/> when it holds one of any length.
    /// </summary>
    protected virtual int? ExternalKeyLimit => null;

    /// <summary>The queued run waits on an approval with a 295-character id, and the decision continues it.</summary>
    /// <returns>A task that completes when the scenario is done.</returns>
    [Fact]
    public async Task A_queued_run_whose_provider_names_the_call_with_a_long_id_waits_and_the_decision_continues_it()
    {
        var calls = new int[1];
        await using var host = await StartAsync(LongCallId, "long-call-agent", calls);

        using var request = new HttpRequestMessage(HttpMethod.Post, Api("agents/long-call-agent/run"))
        {
            Content = JsonContent.Create(new { message = "cancel the order", sessionId = "session-long" }),
        };
        request.Headers.Add("Prefer", "respond-async");

        using var accepted = await host.Client.SendAsync(request);

        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());

        var runId = (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();

        await host.WaitForRunStatusAsync(runId, "AwaitingApproval");

        using var listed = await host.Client.GetAsync(Api("approvals/pending"));
        var pending = (await TraconTestHost.ReadJsonAsync(listed)).EnumerateArray().ShouldHaveSingleItem();

        pending.GetProperty("requestId").GetString().ShouldBe("ficc_" + LongCallId);
        calls[0].ShouldBe(0, "the tool ran before anyone approved it");

        using var decided = await host.Client.PostAsJsonAsync(
            Api($"approvals/{pending.GetProperty("id").GetGuid()}/decide"),
            new { approved = true });

        decided.StatusCode.ShouldBe(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        using var runsOfSession = await host.Client.GetAsync(Api("runs?sessionId=session-long"));
        var resumedRunId = (await TraconTestHost.ReadJsonAsync(runsOfSession)).EnumerateArray()
            .Select(static run => run.GetProperty("id").GetGuid())
            .Single(id => id != runId);

        await host.WaitForRunStatusAsync(resumedRunId, "Completed");
        calls[0].ShouldBe(1, "the approved tool runs once");
    }

    /// <summary>
    /// A workflow whose agent has a 190-character name waits on a request whose id is over 240 characters; the request is in
    /// the tenant's inbox, and its answer continues the workflow.
    /// </summary>
    /// <returns>A task that completes when the scenario is done.</returns>
    [Fact]
    public async Task A_workflow_agent_with_a_long_name_waits_in_the_inbox_and_the_answer_continues_the_workflow()
    {
        var calls = new int[1];
        await using var host = await StartAsync("call-1", LongAgentName, calls);

        using (var saved = await host.Client.PutAsJsonAsync(
                   Api("workflows/long-agent-flow"),
                   new { kind = "Sequential", agentNames = new[] { LongAgentName } }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        }

        Guid runId;

        using (var started = await host.Client.PostAsJsonAsync(Api("workflows/long-agent-flow/run"), new { message = "go" }))
        {
            started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
            runId = await FirstRunIdAsync(started);
        }

        await host.WaitForRunStatusAsync(runId, "AwaitingInput");

        using var inbox = await host.Client.GetAsync(Api("workflows/requests"));

        inbox.StatusCode.ShouldBe(HttpStatusCode.OK, await inbox.Content.ReadAsStringAsync());

        var listed = (await TraconTestHost.ReadJsonAsync(inbox)).EnumerateArray().ShouldHaveSingleItem();
        var requestId = listed.GetProperty("requestId").GetString().ShouldNotBeNull();

        listed.GetProperty("runId").GetGuid().ShouldBe(runId);
        requestId.Length.ShouldBeGreaterThan(240);
        listed.GetProperty("portId").GetString().ShouldNotBeNull().Length.ShouldBe(LongAgentName.Length + 43);

        using var answered = await host.Client.PostAsJsonAsync(
            Api($"workflows/runs/{runId}/respond"),
            new { requestId, approved = true });

        answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());

        await host.WaitForRunStatusAsync(await FirstRunIdAsync(answered), "Completed");
        calls[0].ShouldBe(1, "the approved tool runs once");
    }

    /// <summary>
    /// A request id over the store's limit (an agent name of 190 and a call id of 200 make one over 440) is refused by the
    /// inbox by name; the run still waits and still lists the request it waits on, and its answer is refused with a
    /// <c>400</c> before anything is written. A store without a limit lists it and takes the answer.
    /// </summary>
    /// <returns>A task that completes when the scenario is done.</returns>
    [Fact]
    public async Task A_request_id_over_the_stores_limit_is_left_out_of_the_inbox_by_name_and_the_run_still_lists_it()
    {
        await using var host = await StartAsync("call_" + new string('c', 195), LongAgentName, new int[1]);

        using (var saved = await host.Client.PutAsJsonAsync(
                   Api("workflows/long-request-flow"),
                   new { kind = "Sequential", agentNames = new[] { LongAgentName } }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        }

        Guid runId;

        using (var started = await host.Client.PostAsJsonAsync(Api("workflows/long-request-flow/run"), new { message = "go" }))
        {
            started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
            runId = await FirstRunIdAsync(started);
        }

        await host.WaitForRunStatusAsync(runId, "AwaitingInput");

        using var ofRun = await host.Client.GetAsync(Api($"workflows/runs/{runId}/requests"));
        var request = (await TraconTestHost.ReadJsonAsync(ofRun)).EnumerateArray().ShouldHaveSingleItem();

        request.GetProperty("requestId").GetString().ShouldNotBeNull().Length.ShouldBeGreaterThan(400);

        using var inbox = await host.Client.GetAsync(Api("workflows/requests"));
        var listed = (await TraconTestHost.ReadJsonAsync(inbox)).EnumerateArray().ToList();

        var runsBefore = await RunIdsAsync(host);
        var requestId = request.GetProperty("requestId").GetString()!;

        using var answered = await host.Client.PostAsJsonAsync(
            Api($"workflows/runs/{runId}/respond"),
            new { requestId, approved = true });

        if (ExternalKeyLimit is null)
        {
            listed.ShouldHaveSingleItem().GetProperty("runId").GetGuid().ShouldBe(runId);
            answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());
            await host.WaitForRunStatusAsync(await FirstRunIdAsync(answered), "Completed");

            return;
        }

        listed.ShouldBeEmpty();
        host.Logs.AllText.ShouldContain("could not be written", Case.Sensitive);
        host.Logs.AllText.ShouldContain("workflow_requests.request_id", Case.Sensitive);
        host.Logs.AllText.ShouldNotContain("String or binary data would be truncated", Case.Sensitive);

        // The answer is refused by name before the gate writes anything: no audit entry, no run row (a Failed one
        // included), and the run still waits.
        var refusal = await answered.Content.ReadAsStringAsync();

        answered.StatusCode.ShouldBe(HttpStatusCode.BadRequest, refusal);
        refusal.ShouldContain(ExternalKeyLimit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Case.Sensitive);
        refusal.ShouldNotContain(requestId, Case.Sensitive);
        (await RunIdsAsync(host)).ShouldBe(runsBefore, ignoreOrder: true);

        using var audit = await host.Client.GetAsync(Api("audit?action=workflow.respond"));

        (await TraconTestHost.ReadJsonAsync(audit)).EnumerateArray().ShouldBeEmpty();
        (await host.WaitForRunStatusAsync(runId, "AwaitingInput")).ShouldBe("AwaitingInput");
    }

    private static async Task<List<Guid>> RunIdsAsync(TraconTestHost host)
    {
        using var response = await host.Client.GetAsync(Api("runs?take=100"));

        return [.. (await TraconTestHost.ReadJsonAsync(response)).EnumerateArray().Select(static run => run.GetProperty("id").GetGuid())];
    }

    private Task<TraconTestHost> StartAsync(string callId, string agentName, int[] calls)
    {
        var database = NewDatabase();

        return TraconTestHost.StartAsync(configureTracon: builder =>
        {
            database.Use(builder);

            builder.AddModelProvider(new LongCallIdProvider(callId))
                .AddTool(
                    (Func<string, string>)(orderId =>
                    {
                        Interlocked.Increment(ref calls[0]);

                        return $"{orderId} canceled.";
                    }),
                    name: Tool,
                    description: "Cancels an order.",
                    configure: static options => options.RequiresApproval = true)
                .AddAgent(new AgentDefinition
                {
                    Name = agentName,
                    Instructions = "Cancel the order.",
                    Model = new ModelBinding { Provider = Provider, Model = Provider + "-1" },
                    ToolNames = [Tool],
                });

            builder.UseWorkflows();
            builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        });
    }

    /// <summary>The run id the first frame of a streamed response names.</summary>
    private static async Task<Guid> FirstRunIdAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n')
            .First(static line => line.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];

        return JsonDocument.Parse(data).RootElement.GetProperty("runId").GetGuid();
    }

    /// <summary>
    /// A model that calls <see cref="Tool"/> under the call id it was given, and answers with the tool's result once the result
    /// is in the conversation.
    /// </summary>
    private sealed class LongCallIdProvider(string callId) : IModelProvider
    {
        public string Name => Provider;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = Provider + "-1", SupportsTools = true }];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(callId);

        private sealed class Client(string callId) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Turn(messages))));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();

                yield return new ChatResponseUpdate(ChatRole.Assistant, Turn(messages));
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }

            private List<AIContent> Turn(IEnumerable<ChatMessage> messages)
            {
                var result = messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>().LastOrDefault();

                return result is not null
                    ? [new TextContent($"Done: {result.Result}")]
                    : [new FunctionCallContent(callId, Tool, new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = "ORD-7" })];
            }
        }
    }
}
