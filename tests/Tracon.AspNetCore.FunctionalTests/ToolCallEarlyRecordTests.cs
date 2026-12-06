using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A tool call that reported a measurement is stored the moment it ends, once, whichever way the run then goes.
/// </summary>
/// <remarks>
/// <para>
/// A run that does not stream used to write its tool rows when it closed, so a process that died before that left the
/// amount a paid tool reported in no row, and the closer that counts the run found nothing. The outermost layer of the
/// tool chain now writes such a call's row when the call ends and keeps it in the run's ledger; the recorder that reads the
/// call later writes its events and not a second row.
/// </para>
/// <para>
/// Every case runs through the real host and the real tool-call loop: a tool body is called by Microsoft Agent Framework,
/// never by the test.
/// </para>
/// </remarks>
public sealed class ToolCallEarlyRecordTests
{
    private const string Agent = "paying-agent";
    private const string Provider = "paying-model";
    private const string Paid = "pay";
    private const string OtherPaid = "pay_more";
    private const string Hold = "hold";

    [Fact]
    public async Task A_paid_call_of_a_run_that_does_not_stream_is_one_row_one_event_and_one_amount()
    {
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartAsync(
            new FakeModelProvider(Provider).CallsTool(Paid).EchoesLastToolResult("Done: "),
            quota);

        var response = await (await ResolveAsync(host)).RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldContain("paid", Case.Sensitive);

        var run = await SingleRunAsync(host);

        await AssertOnePaidCallAsync(host, run.Id, quota, 0.3m);
    }

    [Fact]
    public async Task A_paid_call_of_a_streaming_run_is_one_row_one_event_and_one_amount()
    {
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartAsync(
            new FakeModelProvider(Provider).CallsTool(Paid).EchoesLastToolResult("Done: "),
            quota);

        using (var response = await host.Client.PostAsJsonAsync(
                   new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative),
                   new AgentRunRequest { Message = "go" },
                   TestContext.Current.CancellationToken))
        {
            (await SseReader.ReadAllAsync(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken)))[^1]
                .Event.ShouldBe("done");
        }

        var run = await SingleRunAsync(host);

        run.IsStreaming.ShouldBeTrue();

        var row = await AssertOnePaidCallAsync(host, run.Id, quota, 0.3m);

        row.Duration.ShouldNotBeNull("the row of a streaming run carries the duration the tool chain measured");
    }

    [Fact]
    public async Task Two_calls_with_one_identity_are_two_rows_each_written_once()
    {
        // A model that gives every call the same identity (a retry, a model with a fixed identity): the rows are matched
        // to the calls one by one, not by identity.
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartAsync(new FixedIdentityProvider(Provider, Paid, calls: 2), quota);

        var response = await (await ResolveAsync(host)).RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("done");

        var run = await SingleRunAsync(host);
        var rows = await RowsAsync(host, run.Id);

        rows.Count.ShouldBe(2, "two calls are two rows");
        rows.ShouldAllBe(static row => string.Equals(row.ToolCallId, FixedIdentityProvider.CallId, StringComparison.Ordinal));
        rows.ShouldAllBe(static row => row.Usage != null && row.Usage.Cost == 0.3m);
        rows.Select(static row => row.Id).Distinct().Count().ShouldBe(2);

        var events = await ToolEventsAsync(host, run.Id);

        events.Count(static e => e.Type == RunEventType.ToolInvoking).ShouldBe(2);
        events.Count(static e => e.Type == RunEventType.ToolInvoked).ShouldBe(2);
    }

    [Fact]
    public async Task Paid_calls_that_run_at_the_same_time_each_keep_their_own_row_and_amount()
    {
        // Barrier(2): neither body returns before both have entered, so the two calls are stored concurrently.
        using var barrier = new Barrier(2);
        var quota = new EntryRecordingQuotaStore();

        await using var host = await TraconTestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider(Provider)
                    .CallsTools((Paid, null), (OtherPaid, null))
                    .RespondsWith("both done"))
                .AddTool((Func<Task<string>>)(() => Task.Run(() => PayAfter(barrier, 0.3m))), name: Paid)
                .AddTool((Func<Task<string>>)(() => Task.Run(() => PayAfter(barrier, 0.2m))), name: OtherPaid)
                .AddAgent(new AgentDefinition
                {
                    Name = Agent,
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding
                    {
                        Provider = Provider,
                        Model = "paying-1",
                        ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = true },
                    },
                    ToolNames = [Paid, OtherPaid],
                }),
            configureServices: services => ConfigureQuota(services, quota));

        (await (await ResolveAsync(host)).RunAsync("go", cancellationToken: TestContext.Current.CancellationToken))
            .Text.ShouldBe("both done");

        var run = await SingleRunAsync(host);
        var rows = await RowsAsync(host, run.Id);

        rows.Count.ShouldBe(2);
        rows.Single(static row => string.Equals(row.ToolName, Paid, StringComparison.Ordinal)).Usage.ShouldNotBeNull().Cost.ShouldBe(0.3m);
        rows.Single(static row => string.Equals(row.ToolName, OtherPaid, StringComparison.Ordinal)).Usage.ShouldNotBeNull().Cost.ShouldBe(0.2m);
        rows.Select(static row => row.ToolCallId).Distinct(StringComparer.Ordinal).Count().ShouldBe(2);

        var events = await ToolEventsAsync(host, run.Id);

        foreach (var row in rows)
        {
            events.Count(e => e.Type == RunEventType.ToolInvoked && string.Equals(e.ToolCallId, row.ToolCallId, StringComparison.Ordinal)).ShouldBe(1);
        }

        quota.Entries.Where(entry => entry.RunId == run.Id).Sum(static entry => entry.Cost ?? 0m).ShouldBe(0.5m);
    }

    [Fact]
    public async Task A_store_that_cannot_take_the_row_leaves_the_call_and_the_run_as_they_were()
    {
        var plan = new FaultPlan
        {
            Fail = static call => string.Equals(call.Method, nameof(IRunStore.RecordToolInvocationAsync), StringComparison.Ordinal)
                ? new InvalidOperationException("The store is unavailable.")
                : null,
        };
        using var meterFactory = new TestMeterFactory();
        using var collector = new MetricCollector(meterFactory.Meter);

        await using var host = await StartAsync(
            new FakeModelProvider(Provider).CallsTool(Paid).EchoesLastToolResult("Done: "),
            quota: null,
            services =>
            {
                services.AddSingleton<IRunStore>(_ => FaultProxy<IRunStore>.Create(new InMemoryRunStore(), plan));
                services.AddSingleton<IMeterFactory>(meterFactory);
            });

        var response = await (await ResolveAsync(host)).RunAsync("go", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("Done: \"paid\"", "the model read the tool's result as it was");
        plan.CountOf(nameof(IRunStore.RecordToolInvocationAsync)).ShouldBe(1, "a row that could not be written is not tried again");
        collector.Snapshot(TraconDiagnostics.RunRecordingFailureCounterName)
            .ShouldHaveSingleItem()
            .Tags[TraconDiagnostics.Tags.RecordingStage].ShouldBe(RunRecordingStages.ToolInvocation);
    }

    [Fact]
    public async Task A_paid_call_that_ended_before_the_run_was_cancelled_keeps_its_row_and_amount()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quota = new EntryRecordingQuotaStore();

        await using var host = await StartAsync(
            new FakeModelProvider(Provider).CallsTool(Paid).CallsTool(Hold).RespondsWith("never"),
            quota,
            configureTools: builder => builder.AddTool(
                (Func<CancellationToken, Task<string>>)(async cancellationToken =>
                {
                    held.SetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated

                    return "never";
                }),
                name: Hold));

        using var cancellation = new CancellationTokenSource();

        var run = (await ResolveAsync(host)).RunAsync("go", cancellationToken: cancellation.Token);

        await held.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await run);

        var record = await SingleRunAsync(host);

        record.Status.ShouldBe(RunStatus.Canceled);

        var rows = await RowsAsync(host, record.Id);
        var paid = rows.Single(static row => string.Equals(row.ToolName, Paid, StringComparison.Ordinal));

        paid.Usage.ShouldNotBeNull().Cost.ShouldBe(0.3m, "the row was written with no token: the provider billed the work");
        paid.Succeeded.ShouldBeTrue();
        rows.Single(static row => string.Equals(row.ToolName, Hold, StringComparison.Ordinal)).Error.ShouldBe("The run ended before the tool result arrived.");

        var events = await ToolEventsAsync(host, record.Id);

        events.Count(static e => e.Type == RunEventType.ToolInvoked && string.Equals(e.ToolName, Paid, StringComparison.Ordinal)).ShouldBe(1);
    }

    // --- Arrange ---

    private static Task<TraconTestHost> StartAsync(
        IModelProvider provider,
        EntryRecordingQuotaStore? quota,
        Action<IServiceCollection>? configureServices = null,
        Func<ITraconBuilder, ITraconBuilder>? configureTools = null)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                builder.AddTool((Func<string>)(() => Pay(0.3m)), name: Paid);
                configureTools?.Invoke(builder);
                builder.AddAgent(new AgentDefinition
                {
                    Name = Agent,
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = Provider, Model = "paying-1" },
                    ToolNames = configureTools is null ? [Paid] : [Paid, Hold],
                });
            },
            configureServices: services =>
            {
                if (quota is not null)
                {
                    ConfigureQuota(services, quota);
                }

                configureServices?.Invoke(services);
            });

    private static void ConfigureQuota(IServiceCollection services, EntryRecordingQuotaStore quota)
    {
        services.Configure<TraconOptions>(static options => options.Pricing.Currency = "USD");
        services.AddSingleton<IQuotaStore>(quota);
    }

    private static string Pay(decimal amount)
    {
        TraconToolUsage.Report(new ToolCallUsage
        {
            Unit = ToolUsageUnits.Characters,
            Quantity = 100m,
            Cost = amount,
            Currency = "USD",
        }).ShouldBeTrue();

        return "paid";
    }

    private static string PayAfter(Barrier barrier, decimal amount)
    {
        barrier.SignalAndWait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the two calls did not overlap");

        return Pay(amount);
    }

    // --- Read ---

    private static async Task<ToolInvocationRecord> AssertOnePaidCallAsync(
        TraconTestHost host,
        Guid runId,
        EntryRecordingQuotaStore quota,
        decimal amount)
    {
        var row = (await RowsAsync(host, runId)).ShouldHaveSingleItem("a call is one row");

        row.ToolName.ShouldBe(Paid);
        row.Usage.ShouldNotBeNull().Cost.ShouldBe(amount);
        row.Result.ShouldNotBeNull().ShouldContain("paid", Case.Sensitive);

        var events = await ToolEventsAsync(host, runId);

        events.Count(static e => e.Type == RunEventType.ToolInvoking).ShouldBe(1);
        events.Single(static e => e.Type == RunEventType.ToolInvoked).ToolCallId.ShouldBe(row.ToolCallId);

        var entries = quota.Entries.Where(entry => entry.RunId == runId).ToList();

        entries.Sum(static entry => entry.Runs).ShouldBe(1);
        entries.Sum(static entry => entry.Cost ?? 0m).ShouldBe(amount, "the amount is counted once");

        return row;
    }

    private static async Task<AIAgent> ResolveAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IAgentCatalog>()
                .ResolveAsync(Agent, cancellationToken: TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

    private static async Task<RunRecord> SingleRunAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>()
                .QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

    private static async Task<List<ToolInvocationRecord>> RowsAsync(TraconTestHost host, Guid runId)
        => [.. await host.Services.GetRequiredService<IRunStore>().ListToolInvocationsAsync(runId, TestContext.Current.CancellationToken)];

    private static async Task<List<RunEvent>> ToolEventsAsync(TraconTestHost host, Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in host.Services.GetRequiredService<IRunStore>().ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            if (runEvent.Type is RunEventType.ToolInvoking or RunEventType.ToolInvoked or RunEventType.ToolFailed)
            {
                events.Add(runEvent);
            }
        }

        return events;
    }

    // --- Doubles ---

    /// <summary>A model that calls one tool a number of times, every time with the same call identity, and then answers.</summary>
    private sealed class FixedIdentityProvider(string name, string toolName, int calls) : IModelProvider
    {
        public const string CallId = "fixed-call";

        private int _turns;

        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "paying-1" }];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

        private ChatMessage NextTurn()
            => Interlocked.Increment(ref _turns) <= calls
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(CallId, toolName, arguments: null)])
                : new ChatMessage(ChatRole.Assistant, "done");

        private sealed class Client(FixedIdentityProvider provider) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse(provider.NextTurn()));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();

                var turn = provider.NextTurn();

                yield return new ChatResponseUpdate(turn.Role, turn.Contents);
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
                // The fake client has no resources to release.
            }
        }
    }
}
