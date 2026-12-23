using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Evaluation;

public sealed class EvalJobHandlerTests
{
    private const string TenantId = "tenant";
    private const string AgentName = "customer-support-agent";

    [Fact]
    public async Task Missing_suite_throws_and_the_run_is_never_attempted()
    {
        var evalStore = new InMemoryEvalStore();
        var handler = CreateHandler(evalStore, new MapAgent());
        var context = BuildContext(evalStore, suite: null, items: [], jobId: Guid.NewGuid());

        await Should.ThrowAsync<TraconException>(() => handler.ExecuteAsync(context).AsTask());
    }

    [Fact]
    public async Task Missing_run_record_throws()
    {
        var evalStore = new InMemoryEvalStore();
        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var handler = CreateHandler(evalStore, new MapAgent());

        // Executed directly without creating a run record.
        var context = new JobContext
        {
            MaxAttempts = 3,
            Job = Job(suite, Guid.NewGuid(), []),
            Items = [],
            ReportItemAsync = (_, _) => default,
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

        await Should.ThrowAsync<TraconException>(() => handler.ExecuteAsync(context).AsTask());
    }

    [Fact]
    public async Task Run_completes_when_all_cases_pass()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty","minLength":1}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("first question"), CaseInput("second question")]);

        var reported = new List<JobItemResult>();
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        reported.Count.ShouldBe(2);
        reported.ShouldAllBe(static result => result.Status == JobItemStatus.Completed);

        var completed = await evalStore.GetRunAsync(TenantId, run.Id);
        completed!.Status.ShouldBe(EvalRunStatus.Completed);
        completed.Total.ShouldBe(2);
        completed.Passed.ShouldBe(2);
        completed.Failed.ShouldBe(0);
        completed.AgentVersion.ShouldBe(7);
        completed.ModelId.ShouldBe("gpt-test");

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results.Count.ShouldBe(2);
        results.ShouldAllBe(static result => result.Passed);
        results.ShouldAllBe(static result => result.RunId.HasValue);
    }

    [Fact]
    public async Task Case_that_fails_the_check_is_reported_as_failed()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        agent.Responses["bad question"] = "irrelevant";
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(
            Suite(Checks("""[{"kind":"containsExpected","caseSensitive":false}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [new EvalCase { SuiteId = suite.Id, Seq = 0, Query = "bad question", ExpectedOutput = "expected-word" }]);

        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        reported.Count.ShouldBe(1);
        reported[0].Status.ShouldBe(JobItemStatus.Failed);

        var completed = await evalStore.GetRunAsync(TenantId, run.Id);
        completed!.Status.ShouldBe(EvalRunStatus.Completed);
        completed.Passed.ShouldBe(0);
        completed.Failed.ShouldBe(1);

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results[0].Passed.ShouldBeFalse();
        results[0].FailureReason.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Case_context_reaches_the_agent_as_a_document_message_ahead_of_the_query()
    {
        // EvalCase.Context said "text given to the model as extra
        // context", but the case ran as RunAsync(Query) and the context went to
        // the evaluator only - the agent under test never saw it, so a case
        // measured a different input than the production run it stood for.
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("What is the refund window?") with { Context = "Refunds within 30 days." }]);
        var jobId = Guid.NewGuid();
        await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        await handler.ExecuteAsync(BuildContextForCases(suite, cases, jobId, []));

        var messages = agent.Received.ShouldHaveSingleItem();
        messages.Count.ShouldBe(2);

        // The production order: the document first, as its own message, then
        // the request (AgentEndpoints.BuildMessagesAsync).
        DocumentChannelMessageBuilder.TryGetSummary(messages[0].Contents.ShouldHaveSingleItem(), out var summary).ShouldBeTrue();
        summary.Name.ShouldBe("context");
        messages[0].Text.ShouldStartWith("-----BEGIN TRACON DOCUMENT-----");
        messages[0].Text.ShouldContain("Refunds within 30 days.");
        messages[1].Role.ShouldBe(ChatRole.User);
        messages[1].Text.ShouldBe("What is the refund window?");
    }

    [Fact]
    public async Task Promoted_context_reaches_the_agent_as_the_documents_the_run_sent()
    {
        // A promoted case keeps the run's document channel messages verbatim
        // in Context; each goes back to the agent as its own document, under
        // its own name, so the case repeats the run's messages instead of
        // folding them into one document named "context".
        var first = DocumentChannelMessageBuilder.Build(new AgentRunDocument { Name = "policy.md", Content = "Refunds within 30 days." });
        var second = DocumentChannelMessageBuilder.Build(new AgentRunDocument { Name = "faq.md", Content = "Shipping takes 2 days." });

        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("Summarize both.") with { Context = first.Text + "\n" + second.Text }]);
        var jobId = Guid.NewGuid();
        await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        await handler.ExecuteAsync(BuildContextForCases(suite, cases, jobId, []));

        var messages = agent.Received.ShouldHaveSingleItem();
        messages.Select(static message => message.Text).ShouldBe([first.Text, second.Text, "Summarize both."]);

        DocumentChannelMessageBuilder.TryGetSummary(messages[0].Contents.Single(), out var firstSummary).ShouldBeTrue();
        DocumentChannelMessageBuilder.TryGetSummary(messages[1].Contents.Single(), out var secondSummary).ShouldBeTrue();
        DocumentChannelMessageBuilder.TryGetSummary(first.Contents.Single(), out var expectedFirst).ShouldBeTrue();
        DocumentChannelMessageBuilder.TryGetSummary(second.Contents.Single(), out var expectedSecond).ShouldBeTrue();
        firstSummary.ShouldBe(expectedFirst);
        secondSummary.ShouldBe(expectedSecond);
    }

    [Fact]
    public async Task Case_context_still_reaches_the_evaluator()
    {
        // The agent now sees the context, and the evaluator keeps seeing it:
        // a groundedness-style check needs the reference text it judges against.
        var evalStore = new InMemoryEvalStore();
        var evaluatorFactory = new CapturingEvaluatorFactory();
        var handler = new EvalJobHandler(
            evalStore,
            new SingleAgentCatalog(new MapAgent(), version: 7, modelId: "gpt-test"),
            Parameterized(new InMemoryAgentDefinitionStore(), CreateCompiler()),
            new EvalCheckRegistry([]),
            evaluatorFactory,
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("What is the refund window?") with { Context = "Refunds within 30 days." }]);
        var jobId = Guid.NewGuid();
        await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        await handler.ExecuteAsync(BuildContextForCases(suite, cases, jobId, []));

        var item = evaluatorFactory.Items.ShouldHaveSingleItem();
        item.Context.ShouldBe("Refunds within 30 days.");
        item.Query.ShouldBe("What is the refund window?");
    }

    [Fact]
    public async Task Cancelled_run_closes_as_cancelled()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("first"), CaseInput("second")]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        var items = cases.Select(static (evalCase, seq) => Item(seq, evalCase.Id)).ToArray();
        var calls = 0;

        var context = new JobContext
        {
            MaxAttempts = 3,
            Job = Job(suite, jobId, items),
            Items = items,
            ReportItemAsync = (_, _) => default,
            IsCancelledAsync = _ =>
            {
                calls++;
                return new ValueTask<bool>(calls > 0);
            },
        };

        await handler.ExecuteAsync(context);

        agent.Calls.ShouldBeEmpty();

        var completed = await evalStore.GetRunAsync(TenantId, run.Id);
        completed!.Status.ShouldBe(EvalRunStatus.Cancelled);
    }

    [Fact]
    public async Task NumRepetitions_case_is_counted_failed_when_one_repetition_fails()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var responses = new Queue<string>(["a long enough answer", "sh"]);
        agent.ResponseFactory = _ => responses.Dequeue();
        var handler = CreateHandler(evalStore, agent);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty","minLength":5}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("question")]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(
            suite,
            cases,
            jobId,
            reported,
            payloadOverride: PayloadWithRepetitions(suite.Name, 2));

        await handler.ExecuteAsync(context);

        reported[0].Status.ShouldBe(JobItemStatus.Failed);

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Version_in_the_payload_is_pinned_and_run_against_that_version()
    {
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var catalog = new SingleAgentCatalog(agent, version: 7, modelId: "gpt-test");
        var definitions = new InMemoryAgentDefinitionStore();

        for (var version = 1; version <= 3; version++)
        {
            await definitions.SaveAsync(TestData.Definition(AgentName), TestContext.Current.CancellationToken);
        }

        var handler = new EvalJobHandler(
            evalStore,
            catalog,
            Parameterized(definitions, CreateCompiler()),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty","minLength":1}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("question")]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(
            suite,
            cases,
            jobId,
            reported,
            payloadOverride: PayloadWithVersion(suite.Name, 3));

        await handler.ExecuteAsync(context);

        // Even though the catalog's current version is 7, the 3 in the payload
        // is pinned: eval runs against a fixed version, not a moving target.
        catalog.LastRequestedVersion.ShouldBe(3);

        var completed = await evalStore.GetRunAsync(TenantId, run.Id);
        completed!.AgentVersion.ShouldBe(3);
    }

    [Fact]
    public async Task A_pinned_version_that_is_gone_fails_the_run_for_good()
    {
        // The version existed when the job was queued; another attempt would not find it either.
        var evalStore = new InMemoryEvalStore();
        var agent = new MapAgent();
        var handler = CreateHandler(evalStore, agent);
        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("question")]);
        var jobId = Guid.NewGuid();
        await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        var thrown = await Should.ThrowAsync<JobPermanentFailureException>(() => handler.ExecuteAsync(
            BuildContextForCases(suite, cases, jobId, [], payloadOverride: PayloadWithVersion(suite.Name, 3))).AsTask());

        thrown.Code.ShouldBe("eval-run.version-not-found");
        agent.Received.ShouldBeEmpty();
    }

    [Fact]
    public async Task Parameterized_agent_case_binds_its_values_before_running()
    {
        var client = new FakeChatClient();
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider(client)), TestData.Registry());
        var definitionStore = new InMemoryAgentDefinitionStore();

        await definitionStore.SaveAsync(TestData.Definition(name: AgentName) with
        {
            Instructions = "Hello {{customer}}.",
            Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
        });

        var evalStore = new InMemoryEvalStore();
        var handler = new EvalJobHandler(
            evalStore,
            new SingleAgentCatalog(new MapAgent(), version: 1, modelId: "gpt-test"),
            Parameterized(definitionStore, compiler),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("question") with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" },
            }]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        // The shared `agent` from the catalog (MapAgent) was never called -
        // each case with a parameter schema compiles and runs its own instance.
        client.LastOptions!.Instructions.ShouldBe("Hello Acme.");

        var completed = await evalStore.GetRunAsync(TenantId, run.Id);
        completed!.Passed.ShouldBe(1);
    }

    [Fact]
    public async Task Parameterized_agent_case_applies_the_same_decorator_pipeline_the_catalog_would()
    {
        // 🚨 CompileParameterizedAsync bypasses IAgentCatalog entirely (not
        // just CompiledAgentCache), so it must NOT go out undecorated - a
        // parameterized eval case would otherwise run with no recording, no
        // telemetry, no tool-approval gate.
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider(new FakeChatClient())), TestData.Registry());
        var definitionStore = new InMemoryAgentDefinitionStore();

        await definitionStore.SaveAsync(TestData.Definition(name: AgentName) with
        {
            Instructions = "Hello {{customer}}.",
            Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
        });

        var decorator = new RecordingAgentDecorator();
        var evalStore = new InMemoryEvalStore();
        var handler = new EvalJobHandler(
            evalStore,
            new SingleAgentCatalog(new MapAgent(), version: 1, modelId: "gpt-test"),
            Parameterized(definitionStore, compiler, new TraconOptions(), decorator),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("question") with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme" },
            }]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        decorator.DecoratedDescriptor.ShouldNotBeNull();
        decorator.DecoratedDescriptor!.Name.ShouldBe(AgentName);
    }

    /// <summary>Grades with MAF's own LocalEvaluator and keeps every item it was handed.</summary>
    private sealed class CapturingEvaluatorFactory : IEvalEvaluatorFactory
    {
        public List<EvalItem> Items { get; } = [];

        public IAgentEvaluator Create(IReadOnlyList<EvalCheck> checks) => new CapturingEvaluator(new LocalEvaluator([.. checks]), Items);

        private sealed class CapturingEvaluator(IAgentEvaluator inner, List<EvalItem> items) : IAgentEvaluator
        {
            public string Name => inner.Name;

            public Task<AgentEvaluationResults> EvaluateAsync(
                IReadOnlyList<EvalItem> evalItems,
                string evalName = "Agent Framework Eval",
                CancellationToken cancellationToken = default)
            {
                items.AddRange(evalItems);
                return inner.EvaluateAsync(evalItems, evalName, cancellationToken);
            }
        }
    }

    private sealed class RecordingAgentDecorator : IAgentDecorator
    {
        public AgentDescriptor? DecoratedDescriptor { get; private set; }

        public int Order => 0;

        public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
        {
            DecoratedDescriptor = descriptor;
            return agent;
        }
    }

    [Fact]
    public async Task Parameterized_agent_case_missing_a_required_value_fails_without_calling_the_model()
    {
        var client = new FakeChatClient();
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider(client)), TestData.Registry());
        var definitionStore = new InMemoryAgentDefinitionStore();

        await definitionStore.SaveAsync(TestData.Definition(name: AgentName) with
        {
            Instructions = "Hello {{customer}}.",
            Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
        });

        var evalStore = new InMemoryEvalStore();
        var handler = new EvalJobHandler(
            evalStore,
            new SingleAgentCatalog(new MapAgent(), version: 1, modelId: "gpt-test"),
            Parameterized(definitionStore, compiler),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));

        // No Parameters at all: the required "customer" value is missing.
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("question")]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        client.CallCount.ShouldBe(0);
        reported[0].Status.ShouldBe(JobItemStatus.Failed);

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results[0].Passed.ShouldBeFalse();
        results[0].FailureReason.ShouldNotBeNullOrWhiteSpace();
        results[0].FailureReason!.ShouldContain("customer");
    }

    [Fact]
    public async Task Parameterized_agent_case_with_a_value_over_the_configured_limit_fails_without_calling_the_model()
    {
        var client = new FakeChatClient();
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider(client)), TestData.Registry());
        var definitionStore = new InMemoryAgentDefinitionStore();

        await definitionStore.SaveAsync(TestData.Definition(name: AgentName) with
        {
            Instructions = "Hello {{customer}}.",
            Parameters = [new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true }],
        });

        var evalStore = new InMemoryEvalStore();
        var handler = new EvalJobHandler(
            evalStore,
            new SingleAgentCatalog(new MapAgent(), version: 1, modelId: "gpt-test"),
            Parameterized(definitionStore, compiler, new TraconOptions { MaxParameterValueLength = 4 }),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty"}]""")));
        var cases = await evalStore.ReplaceCasesAsync(
            suite.Id,
            [CaseInput("question") with
            {
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["customer"] = "Acme Corp" },
            }]);
        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var reported = new List<JobItemResult>();

        var context = BuildContextForCases(suite, cases, jobId, reported);

        await handler.ExecuteAsync(context);

        client.CallCount.ShouldBe(0);
        reported[0].Status.ShouldBe(JobItemStatus.Failed);

        var results = await evalStore.ListCaseResultsAsync(TenantId, run.Id);
        results[0].Passed.ShouldBeFalse();
        results[0].FailureReason.ShouldNotBeNullOrWhiteSpace();
        results[0].FailureReason!.ShouldContain("customer");
    }

    [Fact]
    public async Task A_retry_counts_the_tokens_of_the_cases_an_earlier_attempt_ran_with_those_of_its_own()
    {
        // The attempt that ran the first case died with its sums. The case's run kept its tokens on its record, and the retry that
        // runs the rest reads them from there, so the eval run's total is the whole job's and not the last attempt's.
        var evalStore = new InMemoryEvalStore();
        var runStore = new InMemoryRunStore(tenantContext: FixedTenantContext.Default);
        var handler = CreateHandler(evalStore, new MapAgent(), runStore: runStore);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty","minLength":1}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("first question"), CaseInput("second question")]);

        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));
        var earlierRunId = await RecordEarlierCaseRunAsync(evalStore, runStore, run, cases[0], inputTokens: 120, outputTokens: 30);

        var reported = new List<JobItemResult>();
        var items = new[]
        {
            Item(0, cases[0].Id) with { Status = JobItemStatus.Completed },
            Item(1, cases[1].Id),
        };
        var context = BuildContextForItems(suite, items, jobId, reported);

        await handler.ExecuteAsync(context);

        reported.ShouldHaveSingleItem().Seq.ShouldBe(1, "only the case the earlier attempt did not reach runs again");

        var completed = (await evalStore.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        completed.Passed.ShouldBe(2);
        completed.InputTokens.ShouldBe(120, "the first case's run spent 120, and the second case's fake agent reports none");
        completed.OutputTokens.ShouldBe(30);
        _ = earlierRunId;
    }

    [Fact]
    public async Task A_retry_adds_nothing_for_a_case_whose_run_has_no_record_or_that_never_ran()
    {
        var evalStore = new InMemoryEvalStore();
        var runStore = new InMemoryRunStore(tenantContext: FixedTenantContext.Default);
        var handler = CreateHandler(evalStore, new MapAgent(), runStore: runStore);

        var suite = await evalStore.SaveSuiteAsync(Suite(Checks("""[{"kind":"nonEmpty","minLength":1}]""")));
        var cases = await evalStore.ReplaceCasesAsync(suite.Id, [CaseInput("first question"), CaseInput("second question")]);

        var jobId = Guid.NewGuid();
        var run = await evalStore.CreateRunAsync(Run(suite.Id, jobId));

        // One result names a run the store no longer holds, the other was refused before it ran.
        await evalStore.RecordCaseResultAsync(new EvalCaseResult { EvalRunId = run.Id, CaseId = cases[0].Id, RunId = Guid.NewGuid(), Passed = true });
        await evalStore.RecordCaseResultAsync(new EvalCaseResult { EvalRunId = run.Id, CaseId = cases[1].Id, RunId = null, Passed = false });

        var items = new[]
        {
            Item(0, cases[0].Id) with { Status = JobItemStatus.Completed },
            Item(1, cases[1].Id) with { Status = JobItemStatus.Failed },
        };
        var context = BuildContextForItems(suite, items, jobId, []);

        await handler.ExecuteAsync(context);

        var completed = (await evalStore.GetRunAsync(TenantId, run.Id)).ShouldNotBeNull();

        completed.InputTokens.ShouldBe(0);
        completed.OutputTokens.ShouldBe(0);
    }

    /// <summary>Writes what an earlier attempt left behind for one case: its run with its tokens, and the result that names it.</summary>
    private static async Task<Guid> RecordEarlierCaseRunAsync(
        InMemoryEvalStore evalStore,
        InMemoryRunStore runStore,
        EvalRun evalRun,
        EvalCase evalCase,
        long inputTokens,
        long outputTokens)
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

        await evalStore.RecordCaseResultAsync(new EvalCaseResult { EvalRunId = evalRun.Id, CaseId = evalCase.Id, RunId = runId, Passed = true });

        return runId;
    }

    private static JsonElement PayloadWithVersion(string suiteName, int agentVersion)
        => JsonSerializer.SerializeToElement(new { suiteName, agentVersion });

    private static EvalJobHandler CreateHandler(
        IEvalStore evalStore,
        AIAgent agent,
        int? agentVersion = 7,
        string? modelId = "gpt-test",
        IRunStore? runStore = null)
        => new(
            evalStore,
            new SingleAgentCatalog(agent, agentVersion, modelId),
            Parameterized(new InMemoryAgentDefinitionStore(), CreateCompiler()),
            new EvalCheckRegistry([]),
            new LocalEvalEvaluatorFactory(),
            NullLogger<EvalJobHandler>.Instance,
            closure: runStore is null ? null : RunClosure.For(runStore));

    private static ParameterizedAgentFactory Parameterized(
        IAgentDefinitionStore definitions,
        AgentDefinitionCompiler compiler,
        TraconOptions? options = null,
        params IAgentDecorator[] decorators)
        => new(TestLookups.OverStore(definitions, compiler), compiler, decorators, new StaticOptionsMonitor<TraconOptions>(options ?? new TraconOptions()));

    private static AgentDefinitionCompiler CreateCompiler()
        => new(TestData.Providers(new FakeModelProvider()), TestData.Registry());

    private static EvalSuite Suite(JsonElement checks) => new()
    {
        TenantId = TenantId,
        Name = "customer-support-suite",
        AgentName = AgentName,
        Checks = checks,
    };

    private static EvalCase CaseInput(string query) => new() { SuiteId = Guid.Empty, Seq = 0, Query = query };

    private static EvalRun Run(Guid suiteId, Guid jobId) => new()
    {
        Id = Guid.Empty,
        TenantId = TenantId,
        SuiteId = suiteId,
        JobId = jobId,
        Status = EvalRunStatus.Pending,
        Total = 0,
        StartedAt = DateTimeOffset.UtcNow,
    };

    private static JsonElement Checks(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Payload(string suiteName) => JsonSerializer.SerializeToElement(new { suiteName });

    private static JsonElement PayloadWithRepetitions(string suiteName, int numRepetitions)
        => JsonSerializer.SerializeToElement(new { suiteName, numRepetitions });

    private static JobItemRecord Item(int seq, Guid caseId)
        => new() { Id = Guid.NewGuid(), JobId = Guid.NewGuid(), Seq = seq, Input = caseId.ToString(), Status = JobItemStatus.Pending };

    private static JobRecord Job(EvalSuite? suite, Guid jobId, IReadOnlyList<JobItemRecord> items) => new()
    {
        Id = jobId,
        TenantId = TenantId,
        HandlerKey = JobHandlerKeys.Eval,
        TargetName = suite?.AgentName ?? AgentName,
        Status = JobStatus.Running,
        Payload = Payload(suite?.Name ?? "no-such-suite"),
        TotalItems = items.Count,
        ScheduledFor = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static JobContext BuildContext(
        IEvalStore evalStore,
        EvalSuite? suite,
        IReadOnlyList<JobItemRecord> items,
        Guid jobId)
        => new()
        {
            MaxAttempts = 3,
            Job = Job(suite, jobId, items),
            Items = items,
            ReportItemAsync = (_, _) => default,
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

    private static JobContext BuildContextForCases(
        EvalSuite suite,
        IReadOnlyList<EvalCase> cases,
        Guid jobId,
        List<JobItemResult> reported,
        JsonElement? payloadOverride = null)
    {
        var items = cases.Select(static (evalCase, seq) => Item(seq, evalCase.Id)).ToArray();

        return new JobContext
        {
            MaxAttempts = 3,
            Job = Job(suite, jobId, items) with { Payload = payloadOverride ?? Payload(suite.Name) },
            Items = items,
            ReportItemAsync = (result, _) =>
            {
                reported.Add(result);
                return default;
            },
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };
    }

    /// <summary>A context over the items as they stand, some of them already processed by an earlier attempt.</summary>
    private static JobContext BuildContextForItems(EvalSuite suite, IReadOnlyList<JobItemRecord> items, Guid jobId, List<JobItemResult> reported)
        => new()
        {
            MaxAttempts = 3,
            Job = Job(suite, jobId, items) with { Payload = Payload(suite.Name) },
            Items = items,
            ReportItemAsync = (result, _) =>
            {
                reported.Add(result);
                return default;
            },
            IsCancelledAsync = _ => new ValueTask<bool>(false),
        };

    private sealed class SingleAgentCatalog(AIAgent? agent, int? version, string? modelId) : IAgentCatalog
    {
        public ValueTask<IReadOnlyList<AgentDescriptor>> ListAsync(CancellationToken cancellationToken = default)
            => new((IReadOnlyList<AgentDescriptor>)
            [
                new AgentDescriptor
                {
                    Name = AgentName,
                    Origin = AgentDefinitionOrigin.Code,
                    SourceName = "test",
                    Version = version ?? 1,
                    Model = modelId is null ? null : new ModelBinding { Provider = "openai", Model = modelId },
                },
            ]);

        /// <summary>The version from the last <see cref="ResolveAsync(string, int?, string, CancellationToken)"/> call.</summary>
        public int? LastRequestedVersion { get; private set; }

        public ValueTask<AIAgent?> ResolveAsync(string agentName, AgentResolveOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastRequestedVersion = options?.Version;
            return new(string.Equals(agentName, AgentName, StringComparison.Ordinal) ? agent : null);
        }
    }

    /// <summary>The smallest fake agent that produces a configurable response based on input.</summary>
    private sealed class MapAgent : AIAgent
    {
        public Dictionary<string, string> Responses { get; } = new(StringComparer.Ordinal);

        public Func<string, string>? ResponseFactory { get; set; }

        public List<string> Calls { get; } = [];

        /// <summary>Every message list the agent was called with, in call order.</summary>
        public List<IReadOnlyList<ChatMessage>> Received { get; } = [];

        public override string Name => AgentName;

        public override string? Description => "for testing";

        protected override Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages,
            AgentSession? session = null,
            AgentRunOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            List<ChatMessage> received = [.. messages];
            Received.Add(received);

            var query = received.LastOrDefault()?.Text ?? string.Empty;
            Calls.Add(query);

            var text = ResponseFactory?.Invoke(query)
                ?? (Responses.TryGetValue(query, out var configured) ? configured : $"long enough answer: {query}");

            return Task.FromResult(new AgentResponse(new ChatMessage(ChatRole.Assistant, text)));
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
            => new(new ScriptedSession());

        protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
            JsonElement serializedState,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => new(new ScriptedSession());

        protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
            AgentSession session,
            JsonSerializerOptions? jsonSerializerOptions = null,
            CancellationToken cancellationToken = default)
            => new(EmptyState);

        private static JsonElement EmptyState { get; } = JsonDocument.Parse("{}").RootElement.Clone();

        private sealed class ScriptedSession : AgentSession;
    }
}
