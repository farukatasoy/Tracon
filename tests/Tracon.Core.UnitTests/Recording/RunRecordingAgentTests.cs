using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Recording;

public sealed class RunRecordingAgentTests
{
    [Fact]
    public async Task Successful_run_writes_the_event_sequence()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = CreateAgent(store, new FakeChatClient());

        await agent.RunAsync("hello");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        run.CompletedAt.ShouldNotBeNull();

        var types = await ReadEventTypesAsync(store, run.Id);
        types[0].ShouldBe(RunEventType.RunStarted);
        types[^1].ShouldBe(RunEventType.RunCompleted);
    }

    [Fact]
    public async Task Document_channel_message_is_recorded_separately_and_never_mistaken_for_the_query()
    {
        // 🚨 A document channel message is ChatRole.User too and, when
        // documents are given, precedes the actual query in the message
        // list - RunStarted.Text (the ONLY persisted source for eval-case
        // promotion) must still capture the REAL query, not the
        // document's own content.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = CreateAgent(store, new FakeChatClient());

        var messages = new List<ChatMessage>
        {
            DocumentChannelMessageBuilder.Build(new AgentRunDocument { Name = "policy.md", Content = "Refunds within 30 days." }),
            new ChatMessage(ChatRole.User, "Summarize the attached policy."),
        };

        await agent.RunAsync(messages);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(store, run.Id);

        events[0].Type.ShouldBe(RunEventType.RunStarted);
        events[0].Text.ShouldBe("Summarize the attached policy.");

        var documentEvent = events.Where(static e => e.Type == RunEventType.DocumentAttached).ShouldHaveSingleItem();
        documentEvent.Text.ShouldBe("policy.md");
    }

    [Fact]
    public async Task Document_channel_message_read_back_from_json_is_still_recognized()
    {
        // 🚨 A SQL IRunInputStore keeps messages as JSON, and the
        // marker values come back as JsonElement, not string/int (measured on
        // SQLite, 2026-10-12). A replay or a continuation that re-sends such a
        // stored input recorded the DOCUMENT as the run's query and wrote no
        // DocumentAttached event; promotion read the same marker.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = CreateAgent(store, new FakeChatClient());

        List<ChatMessage> sent =
        [
            DocumentChannelMessageBuilder.Build(new AgentRunDocument { Name = "policy.md", Content = "Refunds within 30 days." }),
            new ChatMessage(ChatRole.User, "Summarize the attached policy."),
        ];

        var json = System.Text.Json.JsonSerializer.Serialize(sent, AIJsonUtilities.DefaultOptions);
        var readBack = System.Text.Json.JsonSerializer.Deserialize<List<ChatMessage>>(json, AIJsonUtilities.DefaultOptions)!;

        // The precondition this test exists for: the round trip really did turn
        // the marker into JsonElement values.
        readBack[0].Contents.Single().AdditionalProperties![DocumentChannelMessageBuilder.DocumentNameProperty]
            .ShouldBeOfType<System.Text.Json.JsonElement>();

        await agent.RunAsync(readBack);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(store, run.Id);

        events[0].Type.ShouldBe(RunEventType.RunStarted);
        events[0].Text.ShouldBe("Summarize the attached policy.");

        var documentEvent = events.Where(static e => e.Type == RunEventType.DocumentAttached).ShouldHaveSingleItem();
        documentEvent.Text.ShouldBe("policy.md");
    }

    [Fact]
    public async Task Event_sequence_numbers_increase_without_gaps()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = CreateAgent(store, new FakeChatClient());

        await agent.RunAsync("hello");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        var sequences = new List<long>();
        await foreach (var runEvent in store.ReadEventsAsync(run.Id))
        {
            sequences.Add(runEvent.Sequence);
        }

        sequences.ShouldBe(Enumerable.Range(0, sequences.Count).Select(static i => (long)i).ToList());
    }

    [Fact]
    public async Task Tool_calls_turn_into_events()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var client = new FakeChatClient(_ => new ChatResponse(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "get_order", new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = 42 })]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", "in transit")]),
            new ChatMessage(ChatRole.Assistant, "Your order is in transit."),
        ]));

        var agent = CreateAgent(store, client);

        await agent.RunAsync("where is my order");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(store, run.Id);

        var invoking = events.Where(static e => e.Type == RunEventType.ToolInvoking).ShouldHaveSingleItem();
        invoking.ToolName.ShouldBe("get_order");
        invoking.ToolCallId.ShouldBe("call-1");
        invoking.Payload!.ShouldContain("id=42");

        var invoked = events.Where(static e => e.Type == RunEventType.ToolInvoked).ShouldHaveSingleItem();
        invoked.ToolCallId.ShouldBe("call-1");
        invoked.Payload.ShouldBe("in transit");
    }

    [Fact]
    public async Task An_mcp_tool_result_is_recorded_instead_of_leaving_the_event_empty()
    {
        // 🚨 A remote MCP tool answers with AIContent blocks. ToolResultText
        // could not read those, so the event payload and the tool invocation
        // record were both written as null: the run record said a tool had
        // been called and nothing about what it answered (the class
        // scan).
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var client = new FakeChatClient(_ => new ChatResponse(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "remote_report", new Dictionary<string, object?>(StringComparer.Ordinal))]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", new TextContent("in transit"))]),
            new ChatMessage(ChatRole.Assistant, "Your order is in transit."),
        ]));

        var agent = CreateAgent(store, client);

        await agent.RunAsync("where is my order");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(store, run.Id);

        var invoked = events.Where(static e => e.Type == RunEventType.ToolInvoked).ShouldHaveSingleItem();
        invoked.Payload.ShouldNotBeNull().ShouldContain("in transit", Case.Sensitive);

        var invocation = (await store.ListToolInvocationsAsync(run.Id)).ShouldHaveSingleItem();
        invocation.Result.ShouldNotBeNull().ShouldContain("in transit", Case.Sensitive);
    }

    [Fact]
    public async Task Streaming_run_writes_text_deltas()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var client = new FakeChatClient(streamingUpdates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, "He"),
            new ChatResponseUpdate(ChatRole.Assistant, "llo"),
        ]);

        var agent = CreateAgent(store, client);

        var received = new List<string>();
        await foreach (var update in agent.RunStreamingAsync("hi"))
        {
            received.Add(update.Text);
        }

        received.ShouldBe(["He", "llo"]);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        run.IsStreaming.ShouldBeTrue();

        var deltas = (await ReadEventsAsync(store, run.Id))
            .Where(static e => e.Type == RunEventType.MessageDelta)
            .Select(static e => e.Text)
            .ToList();

        deltas.ShouldBe(["He", "llo"]);
    }

    [Fact]
    public async Task Run_failure_is_recorded_and_rethrown()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var client = new FakeChatClient(_ => throw new InvalidOperationException("model crashed"));
        var agent = CreateAgent(store, client);

        var exception = await Should.ThrowAsync<TraconException>(async () => await agent.RunAsync("hello"));

        exception.ErrorType.ShouldBe("upstream_error");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull();
        run.Error.Type.ShouldBe("upstream_error");

        // The masked sentence, plus the three facts that tell one provider
        // fault from another. The provider's OWN message never appears - that
        // is what the mask exists for.
        run.Error!.Message.ShouldBe(
            "The model provider request failed. Provider: 'fake', fault: 'InvalidOperationException'.");
        run.Error.Message.ShouldNotContain("model crashed");

        // Class and Fingerprint stay null here on purpose: this agent is built
        // without an IRunErrorClassifier, and a record written with no
        // classifier carries neither. What that identity is classified AS lives
        // in ProviderErrorClassificationTests.
        run.Error.Class.ShouldBeNull();
    }

    [Fact]
    public async Task Error_classifier_is_never_called_on_a_successful_run()
    {
        // Classification is on the hot path and runs only on the error path;
        // it must not allocate on a successful run.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var spy = new SpyRunErrorClassifier();
        var agent = CreateAgent(store, new FakeChatClient(), spy);

        await agent.RunAsync("hello");

        spy.CallCount.ShouldBe(0);
    }

    [Fact]
    public async Task Classifier_result_is_written_to_the_record_on_a_failed_run()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var spy = new SpyRunErrorClassifier();
        var client = new FakeChatClient(_ => throw new InvalidOperationException("model crashed"));
        var agent = CreateAgent(store, client, spy);

        var exception = await Should.ThrowAsync<TraconException>(async () => await agent.RunAsync("hello"));

        exception.ErrorType.ShouldBe("upstream_error");

        spy.CallCount.ShouldBe(1);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Error.ShouldNotBeNull();
        run.Error!.Class.ShouldBe(RunErrorClass.Unknown);
        run.Error.Fingerprint.ShouldBe("spy");
    }

    /// <summary>
    /// A registered <see cref="IRunErrorClassifier"/> is a
    /// consumer extension point running on an already-failing run's
    /// completion path - a bug in it must not stop the run from reaching its
    /// terminal state. Falls back to Tracon's built-in classification.
    /// </summary>
    [Fact]
    public async Task A_throwing_error_classifier_falls_back_to_the_built_in_classifier_and_the_run_still_completes()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var client = new FakeChatClient(_ => throw new InvalidOperationException("model crashed"));
        var agent = CreateAgent(store, client, new ThrowingRunErrorClassifier());

        var exception = await Should.ThrowAsync<TraconException>(async () => await agent.RunAsync("hello"));

        exception.ErrorType.ShouldBe("upstream_error");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull();

        // The built-in classifier's answer for this exact error, computed
        // independently - proves the fallback landed on the SAME class the
        // registered (broken) classifier would have replaced.
        var expected = new DefaultRunErrorClassifier().Classify(run.Error! with { Class = null, Fingerprint = null });
        run.Error.Class.ShouldBe(expected.Class);
        run.Error.Fingerprint.ShouldBe(expected.Fingerprint);
    }

    [Fact]
    public async Task Content_filtered_empty_response_is_recorded_as_content_filtered()
    {
        // A silent empty response is the hardest case to debug: the user sees an
        // empty reply and the record leaves no trace. The record type must
        // therefore be machine-readable, so alert rules can rely on it instead
        // of guessing from the message text.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var client = new FakeChatClient(_ => new ChatResponse
        {
            Messages = [new ChatMessage(ChatRole.Assistant, string.Empty)],
            FinishReason = ChatFinishReason.ContentFilter,
        });

        var agent = CreateAgent(store, client);

        await Should.ThrowAsync<TraconContentFilteredException>(async () => await agent.RunAsync("hi"));

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull();
        run.Error!.Type.ShouldBe(TraconContentFilteredException.ContentFilteredErrorType);
    }

    [Fact]
    public async Task Streaming_content_filter_is_also_recorded_as_content_filtered()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var client = new FakeChatClient(streamingUpdates:
        [
            new ChatResponseUpdate(ChatRole.Assistant, string.Empty) { FinishReason = ChatFinishReason.ContentFilter },
        ]);

        var agent = CreateAgent(store, client);

        await Should.ThrowAsync<TraconContentFilteredException>(async () =>
        {
            await foreach (var _ in agent.RunStreamingAsync("hi"))
            {
                // Frames are consumed; the error arrives at the end of the stream.
            }
        });

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error!.Type.ShouldBe(TraconContentFilteredException.ContentFilteredErrorType);
    }

    [Fact]
    public async Task Store_failure_does_not_interrupt_the_run()
    {
        // Observability must not break functionality.
        var store = new ThrowingRunStore();
        var agent = CreateAgent(store, new FakeChatClient());

        var response = await agent.RunAsync("hello");

        response.Text.ShouldBe("tamam"); // must match FakeChatClient's default reply text
        store.StartAttempts.ShouldBe(1);
    }

    [Fact]
    public async Task No_event_is_written_while_recording_is_disabled()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var agent = CreateAgent(store, new FakeChatClient(), new TraconRunRecordingOptions { Enabled = false });

        await agent.RunAsync("hello");

        (await store.QueryRunsAsync(new RunQuery())).ShouldBeEmpty();
    }

    [Fact]
    public async Task HistoryCompacted_event_is_written_when_compaction_triggers()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider()), TestData.Registry());

        var definition = TestData.Definition() with
        {
            Compaction = new CompactionSettings
            {
                Strategy = CompactionStrategyKind.SlidingWindow,
                TriggerMessages = 2,
                MinimumPreservedTurns = 1,
            },
        };

        var agent = CreateAgent(store, compiler, definition);

        var longConversation = Enumerable.Range(0, 12)
            .Select(static i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}"))
            .ToList();

        await agent.RunAsync(longConversation);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var events = await ReadEventsAsync(store, run.Id);

        events.ShouldContain(static e => e.Type == RunEventType.HistoryCompacted);
    }

    [Fact]
    public async Task Summarization_token_usage_is_added_to_the_run_total()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var mainClient = new FakeChatClient();
        var summarizerUsage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var summarizerClient = new FakeChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary")) { Usage = summarizerUsage });

        var compiler = new AgentDefinitionCompiler(
            TestData.Providers(
                new FakeModelProvider(mainClient, name: "fake"),
                new FakeModelProvider(summarizerClient, name: "summarizer")),
            TestData.Registry());

        var definition = TestData.Definition() with
        {
            Compaction = new CompactionSettings
            {
                Strategy = CompactionStrategyKind.Summarization,
                TriggerMessages = 2,
                MinimumPreservedGroups = 1,
                SummarizationModel = new ModelBinding { Provider = "summarizer", Model = "summarizer-model" },
            },
        };

        var agent = CreateAgent(store, compiler, definition);

        var longConversation = Enumerable.Range(0, 12)
            .Select(static i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}"))
            .ToList();

        await agent.RunAsync(longConversation);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        // The summarization call is a side-channel call, entirely separate from the
        // agent's own AgentResponse; without merging, these tokens would go unrecorded.
        run.Usage.ShouldNotBeNull();
        (run.Usage!.InputTokens >= 100).ShouldBeTrue();
        (run.Usage.OutputTokens >= 20).ShouldBeTrue();
    }

    /// <summary>
    /// The summarization call runs on its own model, but the run priced
    /// its tokens at the agent's model, while the tree budget priced them at the
    /// summarization model. Each share is now priced at the model that spent it.
    /// </summary>
    [Fact]
    public async Task Summarization_tokens_are_priced_at_the_summarization_model()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var mainUsage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100, TotalTokenCount = 1_100 };
        var mainClient = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = mainUsage });
        var summarizerUsage = new UsageDetails { InputTokenCount = 400, OutputTokenCount = 40, TotalTokenCount = 440 };
        var summarizerClient = new FakeChatClient(
            _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "summary")) { Usage = summarizerUsage });

        var mainProvider = new FakeModelProvider(mainClient, name: "fake", models:
        [
            new ModelDescriptor { Name = "priced-model", InputCostPerMillionTokens = 2m, OutputCostPerMillionTokens = 4m },
        ]);
        var summarizerProvider = new FakeModelProvider(summarizerClient, name: "summarizer", models:
        [
            new ModelDescriptor { Name = "summarizer-model", InputCostPerMillionTokens = 100m, OutputCostPerMillionTokens = 300m },
        ]);

        var compiler = new AgentDefinitionCompiler(TestData.Providers(mainProvider, summarizerProvider), TestData.Registry());

        var definition = TestData.Definition() with
        {
            Model = new ModelBinding { Provider = "fake", Model = "priced-model" },
            Compaction = new CompactionSettings
            {
                Strategy = CompactionStrategyKind.Summarization,
                TriggerMessages = 2,
                MinimumPreservedGroups = 1,
                SummarizationModel = new ModelBinding { Provider = "summarizer", Model = "summarizer-model" },
            },
        };

        var resolver = new RunPricingResolver(
            new ModelProviderRegistry([mainProvider, summarizerProvider]),
            Options.Create(new TraconOptions()));

        var agent = TestRunRecording.Agent(
            compiler.Compile(definition),
            store,
            new FixedTenantContext(),
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance,
            modelId: "priced-model",
            modelProvider: "fake",
            pricingResolver: resolver);

        var longConversation = Enumerable.Range(0, 12)
            .Select(static i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}"))
            .ToList();

        await agent.RunAsync(longConversation);

        mainClient.CallCount.ShouldBe(1);
        var summaries = summarizerClient.CallCount;
        summaries.ShouldBeGreaterThan(0);

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        run.Usage.ShouldNotBeNull().InputTokens.ShouldBe(1_000 + (400 * summaries));

        var cost = run.Cost.ShouldNotBeNull();
        cost.Source.ShouldBe(PricingSource.Catalog);
        cost.InputCost.ShouldBe((1_000 * 2m / 1_000_000m) + (400 * summaries * 100m / 1_000_000m));
        cost.OutputCost.ShouldBe((100 * 4m / 1_000_000m) + (40 * summaries * 300m / 1_000_000m));
        cost.InputPricePerMillionTokens.ShouldBeNull();
        cost.OutputPricePerMillionTokens.ShouldBeNull();
    }

    /// <summary>
    /// Verifies that the pricing resolver is actually called and its result is
    /// written to the store. Unlike the other tests, this one constructs
    /// <see cref="RunRecordingAgent"/> WITH modelId/modelProvider/pricingResolver — this
    /// path is what caught a bug (RunEventWriter.CompleteAsync
    /// accepted the new `cost` parameter but never wrote it to RunCompletion).
    /// </summary>
    [Fact]
    public async Task Cost_pipeline_is_computed_and_written_end_to_end()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var usage = new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 500_000, TotalTokenCount = 1_500_000 };
        var client = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = usage });

        var pricedProvider = new FakeModelProvider(client, name: "fake", models:
        [
            new ModelDescriptor { Name = "priced-model", InputCostPerMillionTokens = 2m, OutputCostPerMillionTokens = 4m },
        ]);

        var compiler = new AgentDefinitionCompiler(TestData.Providers(pricedProvider), TestData.Registry());
        var definition = TestData.Definition() with { Model = new ModelBinding { Provider = "fake", Model = "priced-model" } };

        var resolver = new RunPricingResolver(
            new ModelProviderRegistry([pricedProvider]),
            Options.Create(new TraconOptions()));

        var agent = TestRunRecording.Agent(
            compiler.Compile(definition),
            store,
            new FixedTenantContext(),
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance,
            modelId: "priced-model",
            modelProvider: "fake",
            pricingResolver: resolver);

        await agent.RunAsync("hello");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        run.Cost.ShouldNotBeNull();
        run.Cost.Source.ShouldBe(PricingSource.Catalog);
        run.Cost.InputCost.ShouldBe(2m);
        run.Cost.OutputCost.ShouldBe(2m);
    }

    /// <summary>Same pipeline, but with no price defined for the model: cost must be null and source must be Unknown.</summary>
    [Fact]
    public async Task Cost_pipeline_writes_unknown_for_an_unpriced_model()
    {
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext());

        var usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 10, TotalTokenCount = 20 };
        var client = new FakeChatClient(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = usage });

        var provider = new FakeModelProvider(client, name: "fake", models: [new ModelDescriptor { Name = "unpriced-model" }]);
        var compiler = new AgentDefinitionCompiler(TestData.Providers(provider), TestData.Registry());
        var definition = TestData.Definition() with { Model = new ModelBinding { Provider = "fake", Model = "unpriced-model" } };

        var resolver = new RunPricingResolver(new ModelProviderRegistry([provider]), Options.Create(new TraconOptions()));

        var agent = TestRunRecording.Agent(
            compiler.Compile(definition),
            store,
            new FixedTenantContext(),
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance,
            modelId: "unpriced-model",
            modelProvider: "fake",
            pricingResolver: resolver);

        await agent.RunAsync("hello");

        var run = (await store.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();

        run.Cost.ShouldNotBeNull();
        run.Cost.Source.ShouldBe(PricingSource.Unknown);
        run.Cost.InputCost.ShouldBeNull();
        run.Cost.OutputCost.ShouldBeNull();
    }

    private static RunRecordingAgent CreateAgent(
        IRunStore store,
        FakeChatClient client,
        TraconRunRecordingOptions? options = null)
    {
        var compiler = new AgentDefinitionCompiler(
            TestData.Providers(new FakeModelProvider(client)),
            TestData.Registry());

        return CreateAgent(store, compiler, TestData.Definition(), options);
    }

    private static RunRecordingAgent CreateAgent(
        IRunStore store,
        FakeChatClient client,
        IRunErrorClassifier errorClassifier)
    {
        var compiler = new AgentDefinitionCompiler(
            TestData.Providers(new FakeModelProvider(client)),
            TestData.Registry());

        return TestRunRecording.Agent(
            compiler.Compile(TestData.Definition()),
            store,
            new FixedTenantContext(),
            new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance,
            errorClassifier: errorClassifier);
    }

    private static RunRecordingAgent CreateAgent(
        IRunStore store,
        AgentDefinitionCompiler compiler,
        AgentDefinition definition,
        TraconRunRecordingOptions? options = null)
        => TestRunRecording.Agent(
            compiler.Compile(definition),
            store,
            new FixedTenantContext(),
            options ?? new TraconRunRecordingOptions(),
            NullLogger<RunRecordingAgent>.Instance);

    private static async Task<List<RunEvent>> ReadEventsAsync(IRunStore store, Guid runId)
    {
        var events = new List<RunEvent>();
        await foreach (var runEvent in store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static async Task<List<RunEventType>> ReadEventTypesAsync(IRunStore store, Guid runId)
        => (await ReadEventsAsync(store, runId)).Select(static e => e.Type).ToList();

    private sealed class FixedTenantContext : ITenantContext
    {
        public string TenantId => "test";
    }

    private sealed class ThrowingRunStore : IRunStore
    {
        public int StartAttempts { get; private set; }

        public ValueTask<RunRecord> StartRunAsync(RunStartInfo info, CancellationToken cancellationToken = default)
        {
            StartAttempts++;
            throw new InvalidOperationException("store unavailable");
        }

        public ValueTask AppendEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<long?> GetLastEventSequenceAsync(Guid runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<long?>(null);

        public ValueTask<bool> CompleteRunAsync(RunCompletion completion, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<RunRecord?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<RunRecord>> QueryRunsAsync(RunQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<RunRecord>> ListLatestByLabelAsync(LatestRunQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<RunStatistics> GetStatisticsAsync(RunStatisticsQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public IAsyncEnumerable<RunEvent> ReadEventsAsync(Guid runId, long fromSequence = 0, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask RecordToolInvocationAsync(ToolInvocationRecord invocation, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<bool> CompleteLateToolInvocationAsync(LateToolCompletion completion, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<ToolInvocationRecord>> ListToolInvocationsAsync(Guid runId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask RecordNonTokenUsageAsync(NonTokenUsageRecord record, CancellationToken cancellationToken = default) => default;

        public ValueTask<IReadOnlyList<NonTokenUsageRecord>> ListNonTokenUsageAsync(Guid runId, CancellationToken cancellationToken = default) => new([]);

        public ValueTask<IReadOnlyList<ToolUsage>> GetToolUsageAsync(ToolUsageQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<ExperimentVariantResult>> GetExperimentResultsAsync(ExperimentResultsQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<TimeSeriesPoint>> GetTimeSeriesAsync(RunTimeSeriesQuery query, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask UpdateRunCostAsync(
            Guid runId,
            RunCost? cost,
            string? tenantId,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<RunCancellationRequest>> TouchHeartbeatAsync(
            IReadOnlyCollection<Guid> runIds,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<bool> RequestCancellationAsync(
            Guid runId,
            string tenantId,
            DateTimeOffset at,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");

        public ValueTask<IReadOnlyList<RunRecord>> ClaimOrphanedRunsAsync(
            TimeSpan staleAfter,
            int max,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("store unavailable");
    }
}
