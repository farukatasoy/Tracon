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
/// A call to a tool that waits for approval is checked against the tenant's tool policy, the authorization handler
/// and the argument validator BEFORE anyone is asked, through a real host, the real tool-call loop and the real
/// approval agent.
/// </summary>
/// <remarks>
/// <para>
/// What the person who would be asked can see is the whole point: a call the chain is certain to refuse must not
/// open an approval request, because the person would approve something that cannot run and the approval record would
/// say the opposite of what happened. The model reads the same refusal text it reads for a tool without approval, and
/// the run goes on in the same turn.
/// </para>
/// <para>
/// The refusal is still the tool chain's own, and a call that is let through is checked again by the chain after the
/// approval: a permission can be taken away while the request waits.
/// </para>
/// </remarks>
public sealed partial class ApprovalPreCheckTests
{
    private const string AgentName = "precheck-agent";
    private const string Cancel = "cancel_order";
    private const string Refund = "refund_order";
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string Denied = "Not authorized to cancel orders.";

    private static readonly Uri RunUri = new($"/tracon/api/agents/{AgentName}/run", UriKind.Relative);

    [Fact]
    public async Task A_call_the_handler_refuses_opens_no_request_and_the_model_reads_the_refusal()
    {
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Deny(Denied));
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-handler" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal), "no request was opened");
        frames.ShouldContain(static frame => string.Equals(frame.Event, "done", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe([Denied]);

        var call = await OnlyToolCallAsync(host, "s-handler");

        call.AuthorizationDenied.ShouldBeTrue("the record names the refusal as a refusal, the same as for a tool without approval");
        handler.Calls.ShouldBe(1, "the check before the request is the one that counts: the chain does not ask again about a call it was told is refused");
    }

    [Fact]
    public async Task A_call_the_validator_rejects_opens_no_request_and_the_model_reads_the_reason()
    {
        var bodies = new ToolBodies();
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolArgumentsValidator>(new RejectingValidator("The order id is not recognized.")));

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-validator" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["The order id is not recognized."]);

        var call = await OnlyToolCallAsync(host, "s-validator");

        call.Succeeded.ShouldBeFalse();
        call.Error.ShouldBe("The order id is not recognized.");
    }

    [Fact]
    public async Task A_call_the_tenant_policy_refuses_opens_no_request_and_another_tenant_is_still_asked()
    {
        var bodies = new ToolBodies();
        // The first tenant's turn: the call, then the answer after its refusal. The second tenant's turn: the call.
        var model = new FakeModelProvider("precheck-model")
            .CallsTool(Cancel, new { orderId = "ORD-7" })
            .RespondsWith("Understood.")
            .CallsTool(Cancel, new { orderId = "ORD-7" })
            .EchoesLastToolResult();

        await using var host = await StartAsync(
            model,
            bodies,
            configureBuilder: static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));

        // acme lists another tool only: cancel_order is not enabled for it.
        await host.Services.GetRequiredService<ITenantToolPolicyStore>()
            .UpsertAsync("acme", [Refund], [], TestContext.Current.CancellationToken);

        var acme = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-acme" }, tenant: "acme");
        var globex = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-globex" }, tenant: "globex");

        acme.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal), "the tenant's policy refuses the tool: nobody is asked");
        globex.ShouldContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal), "a tenant with no policy is asked as before");
        bodies.Count(Cancel).ShouldBe(0);
        model.Requests[1].Messages.SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Select(static result => result.Result?.ToString())
            .ShouldBe(["This tool is not enabled for this tenant."], "the second request of the model is the first tenant's turn after the refusal");
    }

    [Fact]
    public async Task A_call_that_passes_opens_the_request_and_the_chain_checks_it_again_after_the_approval()
    {
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Allow());
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var first = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-pass" });
        var requestId = ApprovalRequestId(first);

        bodies.Count(Cancel).ShouldBe(0, "the call waits");
        handler.Calls.ShouldBe(1, "asked before the request was opened");

        await StreamAsync(host, Approve("s-pass", requestId));

        bodies.Count(Cancel).ShouldBe(1);
        handler.Calls.ShouldBe(2, "asked again before the body: the check before the request is not the last word");
        ToolResultsSeenBy(model).ShouldBe(["\"cancel_order-done\""], "a result the body produced reaches the model as JSON");
    }

    [Fact]
    public async Task A_permission_taken_away_while_the_request_waits_keeps_the_body_from_running()
    {
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, calls) => calls == 1 ? ToolAuthorizationResult.Allow() : ToolAuthorizationResult.Deny("The permission was withdrawn."));
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var first = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-withdrawn" });

        await StreamAsync(host, Approve("s-withdrawn", ApprovalRequestId(first)));

        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["The permission was withdrawn."]);
        (await CompletedToolCallAsync(host, "s-withdrawn")).AuthorizationDenied.ShouldBeTrue();
    }

    [Fact]
    public async Task A_handler_that_throws_refuses_the_call_before_any_request_and_the_body_does_not_run()
    {
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, _) => throw new InvalidOperationException("the directory is down"));
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler));

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-throws" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["The authorization check failed. This call was denied and can be retried."]);
    }

    [Fact]
    public async Task A_denial_that_carries_no_text_does_not_end_the_run_and_the_model_reads_the_default_sentence()
    {
        // `new ToolAuthorizationResult { IsAllowed = false }` is a legal value. The framework's approval agent does not
        // catch what a rule throws, so a rule that choked on it would fail the whole run.
        var bodies = new ToolBodies();
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolAuthorizationHandler>(
                new ScriptedHandler(static (_, _) => new ToolAuthorizationResult { IsAllowed = false, Reason = "  " })));

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-no-text" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "error", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["This tool call was not authorized."]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_holds_even_when_the_handler_would_allow_the_same_call_a_moment_later(bool harness)
    {
        // The call is let through the approval step only so that the chain can refuse it with its own words. If the
        // chain asked the handler again and got a yes, the body would run with no person ever having approved it.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, calls) => calls == 1 ? ToolAuthorizationResult.Deny(Denied) : ToolAuthorizationResult.Allow());
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler), harness: harness);

        await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-flip" });

        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe([Denied]);
        handler.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_survives_into_the_next_run_when_another_call_of_the_same_batch_still_waits(bool harness)
    {
        // Two calls in one answer: cancel_order is refused, refund_order passes and waits. Only the second is shown. The
        // first is answered in the session until the person answers the second, and it runs in THAT run: the refusal
        // has to travel with the session, or a handler that changed its mind would run the body unasked.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler((request, calls) =>
            string.Equals(request.ToolName, Cancel, StringComparison.Ordinal) && calls == 1
                ? ToolAuthorizationResult.Deny(Denied)
                : ToolAuthorizationResult.Allow());
        var model = new FakeModelProvider("precheck-model")
            .CallsTools((Cancel, new { orderId = "ORD-7" }), (Refund, new { orderId = "ORD-7" }))
            .EchoesLastToolResult();

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<IToolAuthorizationHandler>(handler), harness: harness);

        var first = await StreamAsync(host, new AgentRunRequest { Message = "cancel and refund it", SessionId = "s-batch" });
        var requestId = ApprovalRequestId(first);

        ApprovalToolNames(first).ShouldBe([Refund], "only the call that can run is shown");

        await StreamAsync(host, Approve("s-batch", requestId));

        bodies.Count(Cancel).ShouldBe(0, "the refused call never ran");
        bodies.Count(Refund).ShouldBe(1);
        ToolResultsSeenBy(model).ShouldContain(Denied, StringComparer.Ordinal);
    }

    [Fact]
    public async Task A_rejection_holds_even_when_the_validator_would_accept_the_same_arguments_a_moment_later()
    {
        // The handler allows the call, so only the validator's rejection is held; the chain asks the handler again (the call
        // goes through the authorization layer on its way to the validation layer) and must still not run the body.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Allow());
        var validator = new FlippingValidator(static calls => calls == 1
            ? ToolArgumentsValidationResult.Invalid("The order id is not recognized.")
            : ToolArgumentsValidationResult.Valid);
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services =>
            {
                services.AddSingleton<IToolAuthorizationHandler>(handler);
                services.AddSingleton<IToolArgumentsValidator>(validator);
            });

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-validator-flip" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["The order id is not recognized."]);
        validator.Calls.ShouldBe(1, "the chain does not validate a call the pre-check rejected");
        handler.Calls.ShouldBe(2, "a call the validator rejected still goes through the handler twice: before the request, and in the chain");
    }

    [Fact]
    public async Task A_policy_store_that_was_unreadable_before_the_request_and_is_readable_after_it_does_not_let_the_body_run()
    {
        // The store fails on the first read and answers on every later one, with no policy for the tenant: a tenant with no
        // policy passes the gate. The refusal the failure made is the call's answer.
        var bodies = new ToolBodies();
        var store = new FlippingPolicyStore();
        var model = Model(Cancel);

        await using var host = await StartAsync(model, bodies, services => services.AddSingleton<ITenantToolPolicyStore>(store));

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-store-flip" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe(["The authorization check failed. This call was denied and can be retried."]);
        store.Reads.ShouldBe(1, "the chain did not read the store again for a call the pre-check refused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_of_two_refused_calls_is_refused_call_by_call_and_neither_body_runs(bool concurrent)
    {
        // Both calls are refused before any request; the handler would allow both afterwards. Every call is decided once,
        // with its own refusal, whether the loop runs the calls one after another or at the same time.
        var bodies = new ToolBodies();
        var handler = new ScriptedHandler(static (request, calls) => calls <= 2
            ? ToolAuthorizationResult.Deny($"No {request.ToolName} for you.")
            : ToolAuthorizationResult.Allow());
        var model = new FakeModelProvider("precheck-model")
            .CallsTools((Cancel, new { orderId = "ORD-7" }), (Refund, new { orderId = "ORD-7" }))
            .EchoesLastToolResult();

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolAuthorizationHandler>(handler),
            concurrent: concurrent);

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel and refund it", SessionId = "s-two-refused" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        frames.ShouldContain(static frame => string.Equals(frame.Event, "done", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        bodies.Count(Refund).ShouldBe(0);
        ToolResultsSeenBy(model).Order(StringComparer.Ordinal).ShouldBe([$"No {Cancel} for you.", $"No {Refund} for you."]);
        handler.Calls.ShouldBe(2, "each refused call is asked once");
    }

    [Fact]
    public async Task A_call_a_standing_rule_would_approve_is_still_refused_when_the_handler_refuses_it()
    {
        var bodies = new ToolBodies();
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolAuthorizationHandler>(new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Deny(Denied))));

        await host.Services.GetRequiredService<IToolApprovalRuleStore>().AddAsync(
            new ToolApprovalRule { Id = TraconId.NewId(), TenantId = "default", ToolName = Cancel, CreatedAt = DateTimeOffset.UtcNow },
            TestContext.Current.CancellationToken);

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-rule" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe([Denied]);
    }

    /// <summary>The path the queued run and the approval resume take: no stream, the agent is run and its answer read.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_call_is_answered_in_the_same_buffered_turn_by_a_plain_and_a_harness_agent(bool harness)
    {
        var bodies = new ToolBodies();
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolAuthorizationHandler>(new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Deny(Denied))),
            harness: harness);

        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        var response = await agent.RunAsync([new ChatMessage(ChatRole.User, "cancel it")], session, cancellationToken: TestContext.Current.CancellationToken);

        response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().ShouldBeEmpty();
        response.Text.ShouldContain(Denied, Case.Sensitive);
        bodies.Count(Cancel).ShouldBe(0);
    }

    [Fact]
    public async Task A_refused_call_of_a_harness_agent_opens_no_request_on_the_streamed_path_either()
    {
        var bodies = new ToolBodies();
        var model = Model(Cancel);

        await using var host = await StartAsync(
            model,
            bodies,
            services => services.AddSingleton<IToolAuthorizationHandler>(new ScriptedHandler(static (_, _) => ToolAuthorizationResult.Deny(Denied))),
            harness: true);

        var frames = await StreamAsync(host, new AgentRunRequest { Message = "cancel it", SessionId = "s-harness" });

        frames.ShouldNotContain(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));
        bodies.Count(Cancel).ShouldBe(0);
        ToolResultsSeenBy(model).ShouldBe([Denied]);
    }

    private static FakeModelProvider Model(string tool, int runs = 1)
    {
        var provider = new FakeModelProvider("precheck-model");

        for (var run = 0; run < runs; run++)
        {
            provider.CallsTool(tool, new { orderId = "ORD-7" });
        }

        return provider.EchoesLastToolResult();
    }

    private static Task<TraconTestHost> StartAsync(
        FakeModelProvider provider,
        ToolBodies bodies,
        Action<IServiceCollection>? configureServices = null,
        Action<ITraconBuilder>? configureBuilder = null,
        bool harness = false,
        bool concurrent = false)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider);
                bodies.Register(builder, Cancel);
                bodies.Register(builder, Refund);
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Work on orders.",
                    Model = new ModelBinding
                    {
                        Provider = "precheck-model",
                        Model = "precheck-1",
                        ToolLoop = new ToolLoopSettings { AllowConcurrentToolCalls = concurrent },
                    },
                    ToolNames = [Cancel, Refund],
                    Origin = AgentDefinitionOrigin.Code,
                    Harness = harness ? new HarnessSettings() : null,
                });
                configureBuilder?.Invoke(builder);
            },
            configureServices: configureServices);

    private static async Task<List<SseFrame>> StreamAsync(TraconTestHost host, AgentRunRequest body, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri) { Content = JsonContent.Create(body) };

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var frames = new List<SseFrame>();

        await foreach (var frame in SseReader.ReadAsync(
            await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken))
        {
            frames.Add(frame);
        }

        return frames;
    }

    private static AgentRunRequest Approve(string session, string requestId)
        => new() { SessionId = session, Approvals = [new ToolApprovalDecision { RequestId = requestId, Approved = true }] };

    private static string ApprovalRequestId(List<SseFrame> frames)
    {
        var frame = frames.SingleOrDefault(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));

        frame.ShouldNotBeNull("the run should have opened an approval request");

        using var document = JsonDocument.Parse(frame!.Data);

        return document.RootElement.EnumerateArray().First().GetProperty("requestId").GetString()!;
    }

    private static string[] ApprovalToolNames(List<SseFrame> frames)
    {
        var frame = frames.Single(static frame => string.Equals(frame.Event, "approvals", StringComparison.Ordinal));

        using var document = JsonDocument.Parse(frame.Data);

        return [.. document.RootElement.EnumerateArray().Select(static request => request.GetProperty("toolName").GetString()!)];
    }

    /// <summary>The text of every tool result a model request carried, in the order the requests came, once each.</summary>
    private static string[] ToolResultsSeenBy(FakeModelProvider model)
        => [.. model.Requests[^1].Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(static result => result.Result?.ToString() ?? string.Empty)];

    private static async Task<ToolInvocationRecord> OnlyToolCallAsync(TraconTestHost host, string session)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        var run = (await runs.QueryRunsAsync(new RunQuery { SessionId = session }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem($"runs of session {session}");

        run.Status.ShouldBe(RunStatus.Completed, "the turn finished in the same run: nobody had to answer anything");

        return (await runs.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
    }

    /// <summary>The one tool call of the one run of the session that finished, when the session has more runs than that.</summary>
    private static async Task<ToolInvocationRecord> CompletedToolCallAsync(TraconTestHost host, string session)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();

        var run = (await runs.QueryRunsAsync(new RunQuery { SessionId = session }, TestContext.Current.CancellationToken))
            .Single(static record => record.Status == RunStatus.Completed);

        return (await runs.ListToolInvocationsAsync(run.Id, TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
    }

    private sealed class ToolBodies
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public int Count(string tool)
        {
            lock (_counts)
            {
                return _counts.GetValueOrDefault(tool);
            }
        }

        public void Register(ITraconBuilder builder, string tool)
            => builder.AddTool(
                (Func<string>)(() =>
                {
                    lock (_counts)
                    {
                        _counts[tool] = _counts.GetValueOrDefault(tool) + 1;
                    }

                    return $"{tool}-done";
                }),
                name: tool,
                description: $"Runs {tool}.",
                configure: static options => options.RequiresApproval = true);
    }

    private sealed class ScriptedHandler(Func<ToolAuthorizationRequest, int, ToolAuthorizationResult> decide) : IToolAuthorizationHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(decide(request, Interlocked.Increment(ref _calls)));
    }

    private sealed class FlippingValidator(Func<int, ToolArgumentsValidationResult> decide) : IToolArgumentsValidator
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(decide(Interlocked.Increment(ref _calls)));
    }

    /// <summary>A policy store that throws on its first read and reports no policy on every later one.</summary>
    private sealed class FlippingPolicyStore : ITenantToolPolicyStore
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public ValueTask<TenantToolPolicy?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
            => Interlocked.Increment(ref _reads) == 1
                ? throw new InvalidOperationException("the policy store is down")
                : ValueTask.FromResult<TenantToolPolicy?>(null);

        public ValueTask<TenantToolPolicy> UpsertAsync(
            string tenantId, IReadOnlyList<string> allowedTools, IReadOnlyList<string> grantedPermissions, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> DeleteAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RejectingValidator(string reason) : IToolArgumentsValidator
    {
        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolArgumentsValidationResult.Invalid(reason));
    }
}
