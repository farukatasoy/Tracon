using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Where the provider's words go when <c>RecordProviderErrorText</c> is on, one case for each place a failed run's message can
/// land: the run's events, the workflow event stream, the status of an MCP task, and the two records of the queue that must not
/// carry it (a batch item and its job).
/// </summary>
/// <remarks>
/// <para>
/// The run record and everything that is a view of it carries the text, and the records the queue keeps for itself do not: a
/// batch item is written from the run's failure event, and that event carries the run's message, so the item takes the sentence
/// only. Each case runs with the setting off and on against the same rejecting server. With the setting off nothing in any of
/// these places says what the provider said.
/// </para>
/// <para>
/// The provider is a real client over a local server that answers <c>400</c>, so the message each place holds is the one the
/// whole pipeline produced.
/// </para>
/// </remarks>
public sealed class ProviderErrorTextSinksTests
{
    private const string Reason = "thinking level minimal";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_events_of_a_failed_run_carry_the_text_only_when_asked(bool recordText)
    {
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await ProviderErrorTextTests.StartAsync(server, recordText);

        var run = await ProviderErrorTextTests.RunOnceAsync(host, streamed: false);

        var events = await host.Client.GetStringAsync(new Uri($"/tracon/api/runs/{run.Id}/events", UriKind.Relative), TestContext.Current.CancellationToken);

        (events.Contains("run.failed", StringComparison.Ordinal) || events.Contains("RunFailed", StringComparison.Ordinal))
            .ShouldBeTrue("the run's closing event is in its events");
        AssertText(events, recordText, "the events of the run");
        AssertText(run.Error!.Message, recordText, "the run row");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_workflow_event_stream_and_the_workflows_events_carry_the_text_only_when_asked(bool recordText)
    {
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await StartWorkflowHostAsync(server, recordText);

        using var response = await host.Client.PostAsJsonAsync(
            $"/tracon/api/workflows/{AgentStepHost.Stored}/run",
            new WorkflowRunHttpRequest { Message = "Episode 12" },
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        var frames = await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var stream = string.Join('\n', frames.Select(static frame => frame.Data));
        var runId = JsonDocument.Parse(frames.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal)).Data)
            .RootElement.GetProperty("runId").GetGuid();

        var run = await host.WaitForTerminalRunAsync(runId);

        run.Status.ShouldBe(RunStatus.Failed);
        stream.ShouldContain("RunFailed", Case.Sensitive, "the stream reports the failure");
        AssertText(stream, recordText, "the workflow event stream");
        AssertText(await AgentStepHost.EventsAsync(host, runId), recordText, "the events of the workflow run");
        AssertText(run.Error!.Message, recordText, "the workflow's row");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_status_an_mcp_task_takes_from_the_run_record_carries_the_text_only_when_asked(bool recordText)
    {
        // A poll that lands on another instance of the host has no tool result to hand back (the instance that ran the call keeps
        // it, and it names the sentence only), so the status is built from the run record. That is the path that must follow the
        // setting, and it is read here straight from the mapping so the case does not depend on which instance answered first.
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await ProviderErrorTextTests.StartAsync(server, recordText);

        var run = await ProviderErrorTextTests.RunOnceAsync(host, streamed: false);
        var runs = host.Services.GetRequiredService<IRunStore>();

        var info = await McpTaskStatusMapping.ToTaskInfoAsync(run, cachedOutcome: null, runs, new TraconMcpServerOptions(), TestContext.Current.CancellationToken);

        info.Status.ShouldBe(McpTaskStatus.Failed);

        var status = info.Error.ShouldNotBeNull().GetRawText();

        status.ShouldContain("The model provider request failed.", Case.Sensitive, "the task reports the run's failure");
        AssertText(status, recordText, "the status of the MCP task");
    }

    [Fact]
    public async Task The_tool_result_the_instance_that_ran_an_mcp_call_hands_back_names_the_sentence_only_whatever_the_setting_says()
    {
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseOpenAI(ProviderErrorTextTests.Key, options =>
                {
                    options.Endpoint = server.BaseAddress;
                    options.MaxRetries = 0;
                });
                builder.AddAgent(new AgentDefinition
                {
                    Name = ProviderErrorTextTests.AgentName,
                    Instructions = "Reply briefly.",
                    Model = new ModelBinding { Provider = OpenAIProviderNames.ChatCompletions, Model = "fake-local-model" },
                    Origin = AgentDefinitionOrigin.Code,
                });
                builder.UseMcpServer(options => options.ExposedAgents.Add(ProviderErrorTextTests.AgentName));
            },
            configureServices: static services => services.Configure<TraconOptions>(static options => options.Observability.RecordProviderErrorText = true),
            configureAfterMap: static app => app.MapTraconMcpServer());

        await using var client = await McpTaskTestClient.ConnectAsync(host.Client, "/tracon/mcp");

        var result = await client.CallToolAsync(
            ProviderErrorTextTests.AgentName.Insert(0, "tracon_"),
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = "hello" },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.ShouldBe(true);

        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(static block => block.Text));

        text.ShouldContain("The model provider request failed.", Case.Sensitive);
        text.ShouldNotContain("Provider said", Case.Sensitive);
        text.ShouldNotContain(Reason, Case.Sensitive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_problem_response_of_a_buffered_run_says_the_sentence_only_whatever_the_setting_says(bool recordText)
    {
        // A run answered in one response ends in an HTTP problem response, which is not a view of the run record.
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await ProviderErrorTextTests.StartAsync(server, recordText);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{ProviderErrorTextTests.AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeFalse();
        body.ShouldContain("The model provider request failed.", Case.Sensitive);
        body.ShouldNotContain("Provider said", Case.Sensitive);
        body.ShouldNotContain(Reason, Case.Sensitive);
        body.ShouldNotContain(ProviderErrorTextTests.Key, Case.Sensitive);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_batch_item_and_its_job_keep_the_sentence_only_whatever_the_setting_says(bool recordText)
    {
        await using var server = await ProviderErrorTextTests.RejectingServerAsync();
        await using var host = await StartWorkflowHostAsync(server, recordText);

        using (var saved = await host.Client.PutAsJsonAsync(
                   "/tracon/api/schedules/text-batch",
                   new JobScheduleSaveRequest
                   {
                       HandlerKey = JobHandlerKeys.Workflow,
                       TargetName = AgentStepHost.Stored,
                       Payload = JsonDocument.Parse("""["Episode 12"]""").RootElement,
                   },
                   TestContext.Current.CancellationToken))
        {
            saved.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        using var triggered = await host.Client.PostAsJsonAsync("/tracon/api/schedules/text-batch/trigger", new { }, TestContext.Current.CancellationToken);

        triggered.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await triggered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var jobId = (await TraconTestHost.ReadJsonAsync(triggered)).GetProperty("id").GetGuid();
        var jobs = host.Services.GetRequiredService<IJobStore>();
        var tenant = host.Services.GetRequiredService<ITenantContext>().TenantId;

        var job = await WaitUntil.ValueAsync(
            async () => (await jobs.GetAsync(tenant, jobId, TestContext.Current.CancellationToken))!,
            static candidate => candidate.Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled,
            "the batch job to finish");

        var item = (await jobs.ListItemsAsync(jobId, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        item.Status.ShouldBe(JobItemStatus.Failed);

        // The item is the queue's record: the sentence of the failure and nothing the provider said, in both states.
        item.Error.ShouldNotBeNull().ShouldStartWith("The model provider request failed.");
        item.Error.ShouldNotContain("Provider said");
        item.Error.ShouldNotContain(Reason);
        (job.ErrorMessage ?? string.Empty).ShouldNotContain("Provider said");
        (job.ErrorMessage ?? string.Empty).ShouldNotContain(Reason);

        // The run the item started is the run record: it holds the text exactly when the setting is on.
        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(item.RunId!.Value, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        run.Status.ShouldBe(RunStatus.Failed);
        AssertText(run.Error!.Message, recordText, "the workflow run of the item");
    }

    private static void AssertText(string place, bool recordText, string where)
    {
        if (recordText)
        {
            place.ShouldContain("Provider said:", Case.Sensitive, $"{where} carries the provider's words while the setting is on");
            place.ShouldContain(Reason, Case.Sensitive, where);
        }
        else
        {
            place.ShouldNotContain("Provider said", Case.Sensitive, where);
            place.ShouldNotContain(Reason, Case.Sensitive, where);
        }

        place.ShouldNotContain(ProviderErrorTextTests.Key, Case.Sensitive, where);
    }

    private static Task<TraconTestHost> StartWorkflowHostAsync(FakeOpenAiCompatibleServer server, bool recordText)
        => AgentStepHost.StartAsync(
            new FakeModelProvider("unused"),
            agent: new AgentDefinition
            {
                Name = AgentStepHost.Agent,
                Instructions = "Write.",
                Model = new ModelBinding { Provider = OpenAIProviderNames.ChatCompletions, Model = "fake-local-model" },
                Origin = AgentDefinitionOrigin.Code,
            },
            configure: builder =>
            {
                builder.UseOpenAI(ProviderErrorTextTests.Key, options =>
                {
                    options.Endpoint = server.BaseAddress;
                    options.MaxRetries = 0;
                });
                builder.UseScheduling(static options => options.PollInterval = TimeSpan.FromMilliseconds(20));
            },
            configureServices: services => services.Configure<TraconOptions>(options => options.Observability.RecordProviderErrorText = recordText));
}
