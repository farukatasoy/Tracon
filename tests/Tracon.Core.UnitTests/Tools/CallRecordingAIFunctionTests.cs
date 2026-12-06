using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Tools;

/// <summary>
/// The layer that writes a tool call into the run's ledger: what it records, and that it changes nothing
/// else. Every case runs through a real <see cref="FunctionInvokingChatClient"/>, because the call identity the
/// layer keys on exists only inside the tool-call loop.
/// </summary>
public sealed class CallRecordingAIFunctionTests
{
    [Fact]
    public async Task A_call_that_succeeds_is_recorded_with_the_result_the_loop_reads()
    {
        var ledger = new ToolCallLedger(TimeProvider.System);

        var response = await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create(() => "sunny", "lookup")),
            ledger);

        var call = ledger.Unclaimed().ShouldHaveSingleItem();

        call.Call.Name.ShouldBe("lookup");
        call.Call.CallId.ShouldBe("call-1");
        call.IsSettled.ShouldBeTrue();
        call.Failure.ShouldBeNull();
        call.Result.ShouldNotBeNull().ToString().ShouldBe("sunny");
        response.Text.ShouldBe("done");
    }

    [Fact]
    public async Task A_call_that_throws_is_recorded_with_the_exception_and_the_exception_still_travels()
    {
        // The loop turns the exception into the tool's result for the model; the layer sees it first.
        var ledger = new ToolCallLedger(TimeProvider.System);
        var failure = new InvalidOperationException("upstream connection reset");

        var response = await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create((Func<string>)(() => throw failure), "lookup")),
            ledger);

        var call = ledger.Unclaimed().ShouldHaveSingleItem();

        call.IsSettled.ShouldBeTrue();
        call.Failure.ShouldBeSameAs(failure);
        call.Result.ShouldBeNull();
        response.Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .ShouldHaveSingleItem()
            .Exception.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task A_call_that_the_run_cancels_stays_open()
    {
        // The run ended before the result: the run record says so, so the ledger must not make up an outcome.
        var ledger = new ToolCallLedger(TimeProvider.System);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var function = new CallRecordingAIFunction(AIFunctionFactory.Create(
            async (CancellationToken token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token); // delay: simulated

                return "never";
            },
            "lookup"));

        var run = RunAsync(function, ledger, cancellationToken: cancellation.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await run);

        var call = ledger.Unclaimed().ShouldHaveSingleItem();

        call.IsSettled.ShouldBeFalse();
        call.Failure.ShouldBeNull();
    }

    [Fact]
    public async Task A_call_in_a_run_with_no_ledger_goes_through_untouched()
    {
        var ran = false;

        var response = await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create(() => { ran = true; return "sunny"; }, "lookup")),
            ledger: null);

        ran.ShouldBeTrue();
        response.Text.ShouldBe("done");
    }

    [Fact]
    public async Task A_call_outside_the_tool_call_loop_goes_through_untouched()
    {
        // No call identity exists outside the loop (a tool called by hand): there is nothing to key the call on.
        var ledger = new ToolCallLedger(TimeProvider.System);
        var function = new CallRecordingAIFunction(AIFunctionFactory.Create(() => "sunny", "lookup"));

        TraconRunContext.SetCurrent(Scope(ledger));

        try
        {
            var result = await function.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);

            result?.ToString().ShouldBe("sunny");
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        ledger.Unclaimed().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_chain_composed_twice_around_one_tool_records_the_call_once()
    {
        var ledger = new ToolCallLedger(TimeProvider.System);

        await RunAsync(
            new CallRecordingAIFunction(new CallRecordingAIFunction(AIFunctionFactory.Create(() => "sunny", "lookup"))),
            ledger);

        ledger.Unclaimed().ShouldHaveSingleItem().IsSettled.ShouldBeTrue();
    }

    [Fact]
    public async Task In_the_composed_chain_a_refused_call_is_recorded_with_the_sentence_the_model_reads()
    {
        // The layer sits outside ExplainedFailure and the budget gate: it holds the refusal as the result, and the
        // exception under it stays with the layer that turned it into one.
        var ledger = new ToolCallLedger(TimeProvider.System);
        var ran = false;
        var spent = new AgentRunBudget { MaxTotalCost = 1m };
        spent.RecordUsage(0, 5m);

        var chain = (AIFunction)ToolWrapperChain.Compose(
            new TraconToolRegistration(AIFunctionFactory.Create(() => { ran = true; return "spoken"; }, "speak")),
            new ToolDescriptor { Name = "speak", Effect = ToolEffect.Read },
            new AllowAllToolAuthorizationHandler(),
            TestData.OpenToolPolicy(),
            TestData.NoApprovalPolicies(),
            NoOpToolArgumentsValidator.Instance,
            defaultTimeout: TimeSpan.FromSeconds(30),
            defaultMaxOutputBytes: null,
            attribution: null,
            NullLogger<AuthorizingAIFunction>.Instance,
            NullLogger<TimeoutAIFunction>.Instance,
            NullLogger<ValidatingAIFunction>.Instance);

        await RunAsync(chain, ledger, scope: Scope(ledger) with { Budget = spent }, toolName: "speak");

        ran.ShouldBeFalse();

        var call = ledger.Unclaimed().ShouldHaveSingleItem();

        call.IsSettled.ShouldBeTrue();
        call.Failure.ShouldBeNull();
        call.Result.ShouldBeOfType<string>().ShouldContain("The tool call did not start.", Case.Sensitive);
    }

    // --- A call that reported a measurement is stored when it ends ---

    private static readonly ToolCallUsage Spent = new()
    {
        Unit = ToolUsageUnits.Characters,
        Quantity = 100m,
        Cost = 0.3m,
        Currency = "USD",
    };

    [Fact]
    public async Task A_call_that_reported_a_measurement_is_stored_when_it_ends_and_its_row_kept_in_the_ledger()
    {
        var (store, writer) = await StartedWriterAsync();
        var ledger = new ToolCallLedger(TimeProvider.System);
        var usage = new ToolUsageAccumulator();
        var rowsWhenTheModelReadTheResult = -1;

        await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create(() => { TraconToolUsage.Report(Spent).ShouldBeTrue(); return "spoken"; }, "speak")),
            ledger,
            StoringScope(writer, ledger, usage),
            toolName: "speak",
            onSecondTurn: () => rowsWhenTheModelReadTheResult = RowsAsync(store, writer.RunId).Result.Count);

        rowsWhenTheModelReadTheResult.ShouldBe(1, "the row is in the store before the result goes back to the loop");

        var row = (await RowsAsync(store, writer.RunId)).ShouldHaveSingleItem();

        row.ToolName.ShouldBe("speak");
        row.ToolCallId.ShouldBe("call-1");
        row.Usage.ShouldBe(Spent);
        row.Duration.ShouldNotBeNull();
        ledger.Unclaimed().ShouldHaveSingleItem().Recorded.ShouldNotBeNull().Id.ShouldBe(row.Id);
        usage.Holds("call-1").ShouldBeFalse("the row took the measurement");
    }

    [Fact]
    public async Task A_call_that_reported_nothing_adds_no_store_write()
    {
        var (store, writer) = await StartedWriterAsync();
        var ledger = new ToolCallLedger(TimeProvider.System);

        await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create(() => "sunny", "lookup")),
            ledger,
            StoringScope(writer, ledger, new ToolUsageAccumulator()));

        (await RowsAsync(store, writer.RunId)).ShouldBeEmpty();
        ledger.Unclaimed().ShouldHaveSingleItem().Recorded.ShouldBeNull("the recorder writes it when the run closes, as before");
    }

    [Fact]
    public async Task A_call_that_failed_after_it_reported_a_measurement_is_stored_with_its_failure()
    {
        var (store, writer) = await StartedWriterAsync();
        var ledger = new ToolCallLedger(TimeProvider.System);
        var failure = new InvalidOperationException("upstream connection reset");

        await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create(
                (Func<string>)(() =>
                {
                    TraconToolUsage.Report(Spent).ShouldBeTrue();

                    throw failure;
                }),
                "speak")),
            ledger,
            StoringScope(writer, ledger, new ToolUsageAccumulator()),
            toolName: "speak");

        var row = (await RowsAsync(store, writer.RunId)).ShouldHaveSingleItem();

        row.Succeeded.ShouldBeFalse();
        row.Error.ShouldNotBeNull();
        row.Result.ShouldBeNull();
        row.Usage.ShouldBe(Spent, "the amount was spent before the call failed");
    }

    [Fact]
    public async Task The_row_written_when_a_call_ends_is_field_for_field_the_row_the_recorder_would_write()
    {
        // The same call twice: once stored by the chain, once written by the recorder from the messages of a run that does
        // not stream. Every field but the identity must match, or the row would read differently by who wrote it.
        var clock = new ManualClock();
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal) { ["city"] = "Ankara" };

        var (_, writer) = await StartedWriterAsync();
        var storedLedger = new ToolCallLedger(clock);

        await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create((string city) => { TraconToolUsage.Report(Spent); return "sunny"; }, "lookup")),
            storedLedger,
            StoringScope(writer, storedLedger, new ToolUsageAccumulator()),
            arguments: arguments);

        var stored = storedLedger.Unclaimed().ShouldHaveSingleItem().Recorded.ShouldNotBeNull();

        var ledger = new ToolCallLedger(clock);
        var usage = new ToolUsageAccumulator();
        var scope = StoringScope(writer: null, ledger, usage) with { RunId = writer.RunId };

        var response = await RunAsync(
            new CallRecordingAIFunction(AIFunctionFactory.Create((string city) => { TraconToolUsage.Report(Spent); return "sunny"; }, "lookup")),
            ledger,
            scope,
            arguments: arguments);

        var contents = response.Messages.SelectMany(static message => message.Contents).ToList();
        var tracker = new ToolInvocationTracker(
            scope.RunId,
            measureDuration: false,
            clock,
            usage,
            scope.TenantId,
            scope.ToolAuthorization,
            scope.ToolExplainedFailures,
            ledger);
        var call = contents.OfType<FunctionCallContent>().Single();

        tracker.OnCall(call, source: null, ToolInvocationRecords.FormatArguments(call));

        var written = tracker.OnResult(contents.OfType<FunctionResultContent>().Single(), out var alreadyStored);

        alreadyStored.ShouldBeFalse();
        written.Arguments.ShouldBe("city=Ankara");
        written.Usage.ShouldBe(Spent);
        written.TenantId.ShouldBe("tenant-a");
        written.Duration.ShouldNotBeNull();

        foreach (var property in typeof(ToolInvocationRecord).GetProperties())
        {
            if (string.Equals(property.Name, nameof(ToolInvocationRecord.Id), StringComparison.Ordinal))
            {
                continue;
            }

            property.GetValue(stored).ShouldBe(property.GetValue(written), $"{property.Name} differs by who wrote the row");
        }
    }

    private static async Task<(InMemoryRunStore Store, RunEventWriter Writer)> StartedWriterAsync()
    {
        // The store answers for the run's tenant, as the host's store does.
        var store = new InMemoryRunStore(tenantContext: new FixedTenantContext("tenant-a"));
        var writer = new RunEventWriter(store, new TraconRunRecordingOptions(), NullLogger.Instance, TraconId.NewId(), metrics: null);

        await writer.StartAsync(
            new RunStartInfo { RunId = writer.RunId, AgentName = "test-agent", StartedAt = DateTimeOffset.UtcNow, TenantId = "tenant-a" },
            query: "go");

        return (store, writer);
    }

    private static async Task<IReadOnlyList<ToolInvocationRecord>> RowsAsync(InMemoryRunStore store, Guid runId)
        => await store.ListToolInvocationsAsync(runId, TestContext.Current.CancellationToken);

    private static AgentRunScope StoringScope(RunEventWriter? writer, ToolCallLedger ledger, ToolUsageAccumulator usage)
        => new()
        {
            RunId = writer?.RunId ?? TraconId.NewId(),
            RootRunId = writer?.RunId ?? TraconId.NewId(),
            TenantId = "tenant-a",
            Writer = writer,
            ToolCalls = ledger,
            ToolUsage = usage,
            ToolAuthorization = new ToolAuthorizationAccumulator(),
            ToolExplainedFailures = new ToolExplainedFailureAccumulator(),
        };

    private static AgentRunScope Scope(ToolCallLedger? ledger)
        => new()
        {
            RunId = Guid.NewGuid(),
            RootRunId = Guid.NewGuid(),
            ToolCalls = ledger,
        };

    /// <summary>
    /// Runs one model turn that asks for <paramref name="function"/> and a second that answers, through the real
    /// tool-call loop, inside a run scope. The scope is set in this method's own body: an ambient value written in a
    /// helper does not flow back to its caller.
    /// </summary>
    private static async Task<ChatResponse> RunAsync(
        AIFunction function,
        ToolCallLedger? ledger,
        AgentRunScope? scope = null,
        string toolName = "lookup",
        Action? onSecondTurn = null,
        IDictionary<string, object?>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        var turn = 0;

        using var inner = new FakeChatClient(_ =>
        {
            if (++turn == 1)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", toolName, arguments)]));
            }

            onSecondTurn?.Invoke();

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        });
        using var client = new FunctionInvokingChatClient(inner);

        TraconRunContext.SetCurrent(scope ?? Scope(ledger));

        try
        {
            return await client.GetResponseAsync("go", new ChatOptions { Tools = [function] }, cancellationToken);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }
}
