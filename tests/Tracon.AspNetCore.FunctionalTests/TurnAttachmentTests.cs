using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Which files belong to the turn that is running: every model call of the turn treats the turn's file alike, whether it
/// comes after an approval or in a loop's next iteration, and a file an earlier step of a workflow answered about is past.
/// </summary>
public sealed class TurnAttachmentTests
{
    private const string Responses = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"message","id":"i","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}]}""";

    private static readonly Uri RunUri = new("/tracon/api/agents/reader/run", UriKind.Relative);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task The_call_after_an_approval_treats_the_file_as_the_running_turns(bool harness, bool sqlite)
    {
        using var database = new TempSqliteDatabase("turn-file-approval");
        await using var server = await StartServerAsync();
        var reader = new FakeModelProvider("reader-model").CallsTool("file_it").RespondsWith("Filed.", "You are welcome.");
        await using var host = await StartAsync(
            server.BaseAddress,
            reader,
            Agent() with { ToolNames = ["file_it"], Harness = harness ? new HarnessSettings() : null },
            builder =>
            {
                builder.AddTool((Func<string>)(static () => "filed"), name: "file_it", description: "Files it.", configure: static options => options.RequiresApproval = true);

                if (sqlite)
                {
                    builder.UseSqlite(database.ConnectionString);
                }
            });
        var attachment = await UploadOggAsync(host);

        using var pending = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Transcribe and file it.", SessionId = "s", AttachmentIds = [attachment] });
        var requestId = await ReadApprovalRequestIdAsync(pending);

        using var answered = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { SessionId = "s", Approvals = [new ToolApprovalDecision { RequestId = requestId, Approved = true }] });
        var stream = await answered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        stream.Contains("event: error", StringComparison.Ordinal).ShouldBeFalse(stream);
        server.Bodies.ShouldBeEmpty("the agent's own model cannot read the turn's file, before the approval and after it");
        reader.Requests.Count.ShouldBe(2);
        HoldsTheFile(reader.Requests[1].Messages).ShouldBeTrue();

        // The next turn is a new one: its earlier file is a note, and the agent's own model answers.
        using var next = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Thanks.", SessionId = "s" });
        (await next.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldNotContain("event: error");
        server.Bodies.ShouldHaveSingleItem().ToJsonString().ShouldContain("of type audio/ogg is not included");
    }

    [Fact]
    public async Task A_new_message_beside_an_unanswered_approval_does_not_bring_the_file_back()
    {
        await using var server = await StartServerAsync();
        var reader = new FakeModelProvider("reader-model").CallsTool("file_it").RespondsWith("Filed.");
        await using var host = await StartAsync(
            server.BaseAddress,
            reader,
            Agent() with { ToolNames = ["file_it"] },
            static builder => builder.AddTool((Func<string>)(static () => "filed"), name: "file_it", description: "Files it.", configure: static options => options.RequiresApproval = true));
        var attachment = await UploadOggAsync(host);

        using var pending = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Transcribe and file it.", SessionId = "s", AttachmentIds = [attachment] });
        await ReadApprovalRequestIdAsync(pending);

        using var next = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Never mind. What is the time?", SessionId = "s" });

        (await next.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldNotContain("event: error");
        server.Bodies.ShouldHaveSingleItem().ToJsonString().ShouldContain("of type audio/ogg is not included");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_iteration_of_a_loop_treats_the_file_as_the_running_turns(bool session)
    {
        await using var server = await StartServerAsync();
        var reader = new FakeModelProvider("reader-model").RespondsWith("still working", "ALL DONE");
        await using var host = await StartAsync(
            server.BaseAddress,
            reader,
            Agent() with
            {
                Harness = new HarnessSettings
                {
                    Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = "completionMarker", Marker = "ALL DONE" }], MaxIterations = 4 },
                },
            });
        var attachment = await UploadOggAsync(host);

        using var response = await host.Client.PostAsJsonAsync(
            RunUri,
            new AgentRunRequest { Message = "Transcribe it.", SessionId = session ? "s" : null, AttachmentIds = [attachment] });
        var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        stream.ShouldNotContain("event: error");
        server.Bodies.ShouldBeEmpty("the agent's own model cannot read the turn's file in any iteration");
        reader.Requests.Count.ShouldBe(2);
        reader.Requests.ShouldAllBe(static request => HoldsTheFile(request.Messages));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_after_the_one_that_read_the_file_gets_a_note_and_the_first_reader_does_not(bool transcribed)
    {
        await using var server = await StartServerAsync();
        var transcriber = new FakeModelProvider("reader-model").RespondsWith("The memo says hello.");
        await using var host = await StartAsync(
            server.BaseAddress,
            transcriber,
            Agent() with { Model = new ModelBinding { Provider = OpenAIProviderNames.Responses, Model = "m" } },
            builder => builder
                .AddAgent(Agent() with { Name = "transcriber", Model = new ModelBinding { Provider = "reader-model", Model = "any" } })
                .UseWorkflows()
                .AddWorkflow("memo", services => AgentWorkflowBuilder.BuildSequential(
                    "memo",
                    transcribed
                        ? [Recorder.Instance, services.GetWorkflowAgent("memo", "transcriber"), services.GetWorkflowAgent("memo", "reader")]
                        : [Recorder.Instance, services.GetWorkflowAgent("memo", "reader")])));

        using var response = await host.Client.PostAsJsonAsync("/tracon/api/workflows/memo/run", new WorkflowRunHttpRequest { Message = "Summarize the memo." });
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var runs = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { OnlyRootRuns = false }, TestContext.Current.CancellationToken);
        var step = runs.Single(static run => string.Equals(run.AgentName, "reader", StringComparison.Ordinal));

        if (!transcribed)
        {
            step.Error!.Type.ShouldBe("attachment_unsupported");
            server.Bodies.ShouldBeEmpty();

            return;
        }

        step.Status.ShouldBe(RunStatus.Completed, step.Error?.Message);
        var sent = server.Bodies.ShouldHaveSingleItem().ToJsonString();
        sent.ShouldContain("The memo says hello.");
        sent.ShouldContain("of type audio/ogg is not included");
    }

    private static bool HoldsTheFile(IEnumerable<ChatMessage> messages)
        => messages.SelectMany(static message => message.Contents)
            .Any(static content => content is DataContent { MediaType: "audio/ogg" });

    private static async Task<ScriptedAnswerServer> StartServerAsync()
        => await ScriptedAnswerServer.StartAsync(static async context =>
        {
            context.Request.Body.Position = 0;
            using var reader = new StreamReader(context.Request.Body, leaveOpen: true);

            if (!(await reader.ReadToEndAsync(context.RequestAborted)).Contains("\"stream\":true", StringComparison.Ordinal))
            {
                await context.Response.WriteAsync(Responses, context.RequestAborted);

                return;
            }

            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(
                "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"sequence_number\":1,\"item_id\":\"i\",\"output_index\":0,\"content_index\":0,\"delta\":\"ok\"}\n\n" +
                "event: response.completed\ndata: {\"type\":\"response.completed\",\"sequence_number\":2,\"response\":" + Responses + "}\n\n",
                context.RequestAborted);
        });

    private static AgentDefinition Agent() => new()
    {
        Name = "reader",
        Instructions = "Answer.",
        Model = new ModelBinding
        {
            Provider = OpenAIProviderNames.Responses,
            Model = "m",
            Fallbacks = [new ModelFallback { Provider = "reader-model", Model = "any" }],
        },
        Origin = AgentDefinitionOrigin.Code,
    };

    private static Task<TraconTestHost> StartAsync(Uri endpoint, FakeModelProvider fallback, AgentDefinition agent, Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(builder =>
        {
            builder
                .UseOpenAI("test-key", options =>
                {
                    options.Endpoint = endpoint;
                    options.EnableResponsesSurface = true;
                    options.MaxRetries = 0;
                })
                .AddModelProvider(fallback)
                .AddAgent(agent);
            configure?.Invoke(builder);
        });

    private static async Task<Guid> UploadOggAsync(TraconTestHost host)
    {
        using var content = new MultipartFormDataContent { { new ByteArrayContent([.. "OggS"u8, .. Encoding.ASCII.GetBytes("memo")]), "file", "voice.ogg" } };
        using var uploaded = await host.Client.PostAsync(new Uri("/tracon/api/attachments", UriKind.Relative), content);
        var body = await TraconTestHost.ReadJsonAsync(uploaded);
        uploaded.IsSuccessStatusCode.ShouldBeTrue(body.ToString());

        return body.GetProperty("id").GetGuid();
    }

    private static async Task<string> ReadApprovalRequestIdAsync(HttpResponseMessage response)
    {
        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var approvals = frames.Single(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));

        return JsonDocument.Parse(approvals.Data).RootElement[0].GetProperty("requestId").GetString().ShouldNotBeNull();
    }

    /// <summary>The host's own first step: it answers with a voice memo.</summary>
    private sealed class Recorder : AIAgent
    {
        public static readonly Recorder Instance = new();

        public override string Name => "recorder";

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The pattern's host streams.");

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);

            yield return new AgentResponseUpdate(ChatRole.Assistant, [new DataContent("OggSmemo"u8.ToArray(), "audio/ogg") { Name = "voice.ogg" }])
            {
                AuthorName = "recorder",
            };
        }

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
            => new(new RecorderSession());

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedState,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => new(new RecorderSession());

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => new(JsonDocument.Parse("{}").RootElement.Clone());

        private sealed class RecorderSession : AgentSession;
    }
}
