using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Evaluation;

/// <summary>Multi-turn cases at the job handler: the conversation each turn is sent, and what ends it.</summary>
public sealed class EvalMultiTurnJobHandlerTests
{
    private const string TenantId = "tenant";
    private const string AgentName = "customer-support-agent";

    [Fact]
    public async Task A_single_turn_case_reaches_the_evaluator_with_the_item_it_always_had()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent();
        var evaluators = new CapturingEvaluatorFactory();
        var handler = CreateHandler(evalStore, agent, evaluators: evaluators);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("only question") with { ExpectedOutput = "answer", Context = "background" });

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        var item = evaluators.Items.ShouldHaveSingleItem();
        item.Query.ShouldBe("only question");
        item.Response.ShouldBe("answer 1");
        item.ExpectedOutput.ShouldBe("answer");
        item.Context.ShouldBe("background");
        item.Splitter.ShouldBeNull();
        item.Conversation.ShouldHaveSingleItem().Text.ShouldBe("answer 1");

        var result = (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldHaveSingleItem();
        result.TurnResults.ShouldBeEmpty();
        result.Output.ShouldBe("answer 1");
        result.RunId.ShouldNotBeNull();
        result.Scores.GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task Each_turn_is_judged_as_MAFs_per_turn_item()
    {
        var evalStore = new InMemoryEvalStore();
        var evaluators = new CapturingEvaluatorFactory();
        var handler = CreateHandler(evalStore, new TurnAgent(), evaluators: evaluators);
        var (suite, cases, run) = await ArrangeAsync(
            evalStore,
            Case("first", "second") with { Context = "background" });

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        evaluators.Items.Count.ShouldBe(2);
        var second = evaluators.Items[1];

        second.Query.ShouldBe("second");
        second.Response.ShouldBe("answer 2");
        second.Context.ShouldBe("background");

        // The whole conversation through this turn, split at this turn.
        second.Conversation.Select(static message => message.Text).Skip(1).ShouldBe(["first", "answer 1", "second", "answer 2"]);
        second.Split().ResponseMessages.ShouldHaveSingleItem().Text.ShouldBe("answer 2");
    }

    [Fact]
    public async Task Token_totals_add_every_turn_of_every_repetition()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent { InputTokens = 10, OutputTokens = 3 };
        var handler = CreateHandler(evalStore, agent);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first", "second", "third"));

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value, repetitions: 2));

        var completed = (await evalStore.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();
        completed.InputTokens.ShouldBe(60);
        completed.OutputTokens.ShouldBe(18);
        completed.Passed.ShouldBe(1);

        // Repetition two starts from turn one: its first call carries no history.
        agent.Received.Count.ShouldBe(6);
        agent.Received[3].ShouldHaveSingleItem().Text.ShouldBe("first");

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results.Count.ShouldBe(2);
        results.ShouldAllBe(static result => result.TurnResults.Count == 3);
    }

    [Fact]
    public async Task A_retry_counts_the_tokens_of_every_turn_of_a_case_an_earlier_attempt_ran()
    {
        var evalStore = new InMemoryEvalStore();
        var runStore = new InMemoryRunStore(tenantContext: FixedTenantContext.Default);
        var handler = CreateHandler(evalStore, new TurnAgent(), runStore: runStore);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first", "second"));

        var firstTurn = await RecordRunAsync(runStore, inputTokens: 100, outputTokens: 20);
        var secondTurn = await RecordRunAsync(runStore, inputTokens: 300, outputTokens: 40);

        await evalStore.RecordCaseResultAsync(new EvalCaseResult
        {
            EvalRunId = run.Id,
            CaseId = cases[0].Id,
            RunId = secondTurn,
            Passed = true,
            TurnResults =
            [
                new EvalTurnResult { Turn = 0, RunId = firstTurn, Passed = true },
                new EvalTurnResult { Turn = 1, RunId = secondTurn, Passed = true },
            ],
        });

        var items = new[] { Item(0, cases[0].Id) with { Status = JobItemStatus.Completed } };
        await handler.ExecuteAsync(Context(suite, items, run.JobId!.Value));

        var completed = (await evalStore.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();
        completed.InputTokens.ShouldBe(400);
        completed.OutputTokens.ShouldBe(60);
    }

    [Fact]
    public async Task A_turn_whose_agent_fails_ends_the_case()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent { FailOnCall = 2 };
        var handler = CreateHandler(evalStore, agent);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first", "second", "third"));

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        agent.Received.Count.ShouldBe(2);

        var result = (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldHaveSingleItem();
        result.Passed.ShouldBeFalse();
        result.TurnResults.Count.ShouldBe(2);
        result.TurnResults[0].Passed.ShouldBeTrue();
        result.TurnResults[1].Passed.ShouldBeFalse();
        result.TurnResults[1].Output.ShouldBeNull();
        result.RunId.ShouldBe(result.TurnResults[1].RunId);
        result.Output.ShouldBeNull();
        result.FailureReason.ShouldNotBeNull().ShouldStartWith("turn 2: ");
        (await evalStore.GetRunAsync(TenantId, run.Id))!.Failed.ShouldBe(1);
    }

    [Fact]
    public async Task A_cancellation_inside_a_turn_leaves_the_attempt_without_a_case_result()
    {
        var evalStore = new InMemoryEvalStore();
        using var cancel = new CancellationTokenSource();
        var agent = new TurnAgent { CancelOnCall = (2, cancel) };
        var handler = CreateHandler(evalStore, agent);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first", "second", "third"));

        await Should.ThrowAsync<OperationCanceledException>(
            () => handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value), cancel.Token).AsTask());

        agent.Received.Count.ShouldBe(2);
        (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldBeEmpty();
        (await evalStore.GetRunAsync(TenantId, run.Id))!.Status.ShouldBe(EvalRunStatus.Running);
    }

    [Fact]
    public async Task A_job_cancelled_between_turns_sends_no_further_turn()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent { InputTokens = 7, OutputTokens = 2 };
        var handler = CreateHandler(evalStore, agent);
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first", "second"), Case("never reached"));
        var reported = new List<JobItemResult>();

        var context = Context(suite, cases, run.JobId!.Value, reported: reported, cancelled: () => agent.Received.Count >= 1);
        await handler.ExecuteAsync(context);

        agent.Received.Count.ShouldBe(1);
        reported.ShouldBeEmpty();
        (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldBeEmpty();

        var completed = (await evalStore.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();
        completed.Status.ShouldBe(EvalRunStatus.Cancelled);
        completed.InputTokens.ShouldBe(7);
        completed.OutputTokens.ShouldBe(2);
    }

    [Theory]
    [InlineData(21, "turn two", "A case can have at most 20 turns; this one has 21.")]
    [InlineData(2, " ", "Turn 2 has no query.")]
    public async Task A_case_that_breaks_a_turn_rule_fails_without_reaching_the_model(int turns, string secondQuery, string reason)
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent();
        var handler = CreateHandler(evalStore, agent);
        var followUps = Enumerable.Range(2, turns - 1)
            .Select(turn => new EvalCaseTurn { Query = turn == 2 ? secondQuery : $"turn {turn}" })
            .ToArray();
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case("first") with { FollowUpTurns = followUps });

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        agent.Received.ShouldBeEmpty();
        var result = (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldHaveSingleItem();
        result.Passed.ShouldBeFalse();
        result.RunId.ShouldBeNull();
        result.FailureReason.ShouldBe(reason);
    }

    [Fact]
    public async Task A_case_at_the_turn_limit_runs_every_turn()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent();
        var handler = CreateHandler(evalStore, agent);
        var queries = Enumerable.Range(1, EvalCase.MaxTurns).Select(static turn => $"turn {turn}").ToArray();
        var (suite, cases, run) = await ArrangeAsync(evalStore, Case(queries[0], queries[1..]));

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        agent.Received.Count.ShouldBe(EvalCase.MaxTurns);
        (await evalStore.GetRunAsync(TenantId, run.Id))!.Passed.ShouldBe(1);
    }

    [Fact]
    public async Task Each_turn_is_judged_against_its_own_expectations()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent
        {
            Respond = static call => call == 1
                ? ToolReply("c1", "lookup_order", "shipped")
                : ToolReply("c2", "update_address", "updated"),
        };
        var handler = CreateHandler(evalStore, agent);
        var (suite, cases, run) = await ArrangeAsync(
            evalStore,
            """[{"kind":"toolCallArgsMatch"},{"kind":"containsExpected"}]""",
            Case("where is it?") with
            {
                ExpectedOutput = "shipped",
                ExpectedToolCalls = [new EvalExpectedToolCall { Name = "lookup_order" }],
                FollowUpTurns =
                [
                    new EvalCaseTurn
                    {
                        Query = "send it to Ankara",
                        ExpectedOutput = "updated",
                        ExpectedToolCalls = [new EvalExpectedToolCall { Name = "update_address" }],
                    },
                ],
            });

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        var result = (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldHaveSingleItem();
        result.TurnResults.Select(static turn => turn.Passed).ShouldBe([true, true], result.FailureReason);
    }

    [Fact]
    public async Task A_single_turn_case_keeps_its_result_when_an_evaluator_copies_the_item()
    {
        // A looping agent returns its injected feedback as a user message between its iterations. An evaluator
        // that rebuilds the item drops what the run attached to it; the checks must still read the whole
        // response of a single-turn case, as they did before cases had turns.
        var evalStore = new InMemoryEvalStore();
        var agent = new TurnAgent
        {
            Respond = static _ =>
            [
                .. ToolReply("c1", "lookup_order", "drafted"),
                new ChatMessage(ChatRole.Assistant, [new DataContent(new byte[] { 1 }, "image/png")]),
                new ChatMessage(ChatRole.User, "## Feedback\nTry again."),
                new ChatMessage(ChatRole.Assistant, "final"),
            ],
        };
        var handler = CreateHandler(evalStore, agent, evaluators: new CopyingEvaluatorFactory());
        var (suite, cases, run) = await ArrangeAsync(
            evalStore,
            """[{"kind":"toolCalled","tools":["lookup_order"]},{"kind":"toolCallsPresent"},{"kind":"hasImageContent"},{"kind":"toolCallArgsMatch"}]""",
            Case("where is it?") with { ExpectedToolCalls = [new EvalExpectedToolCall { Name = "lookup_order" }] });

        await handler.ExecuteAsync(Context(suite, cases, run.JobId!.Value));

        var result = (await evalStore.ListCaseResultsAsync(TenantId, run.Id)).ShouldHaveSingleItem();
        result.Passed.ShouldBeTrue(result.FailureReason);
    }

    private static ChatMessage[] ToolReply(string callId, string tool, string text) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(callId, tool)]),
        new(ChatRole.Tool, [new FunctionResultContent(callId, "ok")]),
        new(ChatRole.Assistant, text),
    ];

    private static EvalCase Case(string query, params string[] followUps) => new()
    {
        SuiteId = Guid.Empty,
        Seq = 0,
        Query = query,
        FollowUpTurns = [.. followUps.Select(static followUp => new EvalCaseTurn { Query = followUp })],
    };

    private static Task<(EvalSuite Suite, IReadOnlyList<EvalCase> Cases, EvalRun Run)> ArrangeAsync(
        InMemoryEvalStore evalStore, params EvalCase[] inputs)
        => ArrangeAsync(evalStore, """[{"kind":"nonEmpty"}]""", inputs);

    private static async Task<(EvalSuite Suite, IReadOnlyList<EvalCase> Cases, EvalRun Run)> ArrangeAsync(
        InMemoryEvalStore evalStore, string checks, params EvalCase[] inputs)
    {
        var suite = await evalStore.SaveSuiteAsync(new EvalSuite
        {
            TenantId = TenantId,
            Name = "multi-turn",
            AgentName = AgentName,
            Checks = JsonDocument.Parse(checks).RootElement.Clone(),
        });
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, inputs);
        var run = await evalStore.CreateRunAsync(new EvalRun
        {
            Id = Guid.Empty,
            TenantId = TenantId,
            SuiteId = suite.Id,
            JobId = Guid.NewGuid(),
            Status = EvalRunStatus.Pending,
            Total = cases.Count,
            StartedAt = DateTimeOffset.UtcNow,
        });

        return (suite, cases, run);
    }

    private static JobItemRecord Item(int seq, Guid caseId)
        => new() { Id = Guid.NewGuid(), JobId = Guid.NewGuid(), Seq = seq, Input = caseId.ToString(), Status = JobItemStatus.Pending };

    private static JobContext Context(
        EvalSuite suite,
        IReadOnlyList<EvalCase> cases,
        Guid jobId,
        int repetitions = 1,
        List<JobItemResult>? reported = null,
        Func<bool>? cancelled = null)
        => Context(suite, cases.Select(static (evalCase, seq) => Item(seq, evalCase.Id)).ToArray(), jobId, repetitions, reported, cancelled);

    private static JobContext Context(
        EvalSuite suite,
        JobItemRecord[] items,
        Guid jobId,
        int repetitions = 1,
        List<JobItemResult>? reported = null,
        Func<bool>? cancelled = null)
        => new()
        {
            MaxAttempts = 3,
            Job = new JobRecord
            {
                Id = jobId,
                TenantId = TenantId,
                HandlerKey = JobHandlerKeys.Eval,
                TargetName = suite.AgentName,
                Status = JobStatus.Running,
                Payload = JsonSerializer.SerializeToElement(new { suiteName = suite.Name, numRepetitions = repetitions }),
                TotalItems = items.Length,
                ScheduledFor = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            Items = items,
            ReportItemAsync = (result, _) =>
            {
                reported?.Add(result);
                return default;
            },
            IsCancelledAsync = _ => new ValueTask<bool>(cancelled?.Invoke() == true),
        };

    private static async Task<Guid> RecordRunAsync(InMemoryRunStore runStore, long inputTokens, long outputTokens)
    {
        var runId = TraconId.NewId();

        await runStore.StartRunAsync(new RunStartInfo
        {
            RunId = runId,
            AgentName = AgentName,
            Kind = RunKind.Eval,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = FixedTenantContext.Default.TenantId,
        });
        await runStore.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = inputTokens, OutputTokens = outputTokens, TotalTokens = inputTokens + outputTokens },
        });

        return runId;
    }

    private static EvalJobHandler CreateHandler(
        IEvalStore evalStore,
        AIAgent agent,
        IRunStore? runStore = null,
        IEvalEvaluatorFactory? evaluators = null)
    {
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider()), TestData.Registry());

        return new EvalJobHandler(
            evalStore,
            new OneAgentCatalog(agent),
            new ParameterizedAgentFactory(
                TestLookups.OverStore(new InMemoryAgentDefinitionStore(), compiler),
                compiler,
                [],
                new StaticOptionsMonitor<TraconOptions>(new TraconOptions())),
            new EvalCheckRegistry([]),
            evaluators ?? new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance,
            closure: runStore is null ? null : RunClosure.For(runStore));
    }

    private sealed class CapturingEvaluatorFactory : IEvalEvaluatorFactory
    {
        public List<EvalItem> Items { get; } = [];

        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => new Capture(this, new LocalEvaluator([.. checks]));

        private sealed class Capture(CapturingEvaluatorFactory owner, IAgentEvaluator inner) : IAgentEvaluator
        {
            public string Name => inner.Name;

            public Task<AgentEvaluationResults> EvaluateAsync(
                IReadOnlyList<EvalItem> items, string evalName = "Agent Framework Eval", CancellationToken cancellationToken = default)
            {
                owner.Items.AddRange(items);
                return inner.EvaluateAsync(items, evalName, cancellationToken);
            }
        }
    }

    /// <summary>Hands the checks a copy of each item, the way a consumer's wrapping evaluator may.</summary>
    private sealed class CopyingEvaluatorFactory : IEvalEvaluatorFactory
    {
        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => new Copy(new LocalEvaluator([.. checks]));

        private sealed class Copy(IAgentEvaluator inner) : IAgentEvaluator
        {
            public string Name => inner.Name;

            public Task<AgentEvaluationResults> EvaluateAsync(
                IReadOnlyList<EvalItem> items, string evalName = "Agent Framework Eval", CancellationToken cancellationToken = default)
                => inner.EvaluateAsync(
                    [
                        .. items.Select(static item => new EvalItem(item.Query, item.Response, [.. item.Conversation])
                        {
                            ExpectedOutput = item.ExpectedOutput,
                            Context = item.Context,
                            ExpectedToolCalls = item.ExpectedToolCalls,
                        }),
                    ],
                    evalName,
                    cancellationToken);
        }
    }

    private sealed class OneAgentCatalog(AIAgent agent) : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor { Name = AgentName, Origin = AgentDefinitionOrigin.Code, SourceName = "test", Version = 1 },
            ]);

        public ValueTask<AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
            => new(agent);
    }

    /// <summary>Answers <c>answer N</c> to its Nth call and records the messages of each call.</summary>
    private sealed class TurnAgent : AIAgent
    {
        public List<IReadOnlyList<ChatMessage>> Received { get; } = [];

        public long InputTokens { get; init; }

        public long OutputTokens { get; init; }

        public int FailOnCall { get; init; }

        public (int Call, CancellationTokenSource Source)? CancelOnCall { get; init; }

        /// <summary>The messages the Nth call answers with, instead of <c>answer N</c>.</summary>
        public Func<int, ChatMessage[]>? Respond { get; init; }

        public override string Name => AgentName;

        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Received.Add([.. messages]);
            var call = Received.Count;

            if (call == FailOnCall)
            {
                throw new InvalidOperationException("The model refused.");
            }

            if (CancelOnCall is { } cancel && call == cancel.Call)
            {
                await cancel.Source.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            var response = Respond is { } respond
                ? new AgentResponse([.. respond(call)])
                : new AgentResponse(new ChatMessage(ChatRole.Assistant, $"answer {call}"));

            if (InputTokens > 0 || OutputTokens > 0)
            {
                response.Usage = new UsageDetails { InputTokenCount = InputTokens, OutputTokenCount = OutputTokens };
            }

            return response;
        }

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await RunCoreAsync(messages, session, options, cancellationToken).ConfigureAwait(false);

            foreach (var message in response.Messages)
            {
                yield return new AgentResponseUpdate(message.Role, message.Contents);
            }
        }

        protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedState,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
