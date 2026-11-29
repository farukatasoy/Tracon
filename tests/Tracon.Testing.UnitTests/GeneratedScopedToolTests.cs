// A tool method on these classes is an instance method on purpose: that is the shape under test, whether or not
// the body reads instance data.
#pragma warning disable CA1822

using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Testing;

namespace Tracon.Testing.UnitTests;

/// <summary>
/// An instance method marked <c>[TraconTool]</c>, written by the source generator, called by a real agent run: the
/// model asks for the tool, the registry's chain runs it, and the container is the host's own. A unit test of the
/// generated text cannot tell whether the tool sees the scope the call opened or the empty provider the agent
/// framework hands every tool; only a run can.
/// </summary>
public sealed class GeneratedScopedToolTests
{
    private const string AgentName = "scoped-tool-agent";

    private static async Task<(RunAssertions Run, Observed Observed)> RunAsync(
        FakeModelProvider model,
        IEnumerable<string> toolNames,
        Action<IServiceCollection>? services = null,
        ToolLoopSettings? toolLoop = null)
    {
        var observed = new Observed();

        await using var host = await TraconTestHost.StartAsync(options =>
        {
            options.ModelProvider = model;
            options.ConfigureServices = collection =>
            {
                collection.AddSingleton(observed);
                collection.AddScoped(provider =>
                {
                    var ledger = new ScopedLedger();
                    provider.GetRequiredService<Observed>().Ledgers.Enqueue(ledger);

                    return ledger;
                });
                services?.Invoke(collection);
            };
            options.ConfigureTracon = builder =>
            {
                builder.AddGeneratedTools();
                builder.AddAgent(new AgentDefinition
                {
                    Name = AgentName,
                    Instructions = "Give a short answer.",
                    Model = new ModelBinding { Provider = model.Name, Model = "fake-model", ToolLoop = toolLoop },
                    ToolNames = [.. toolNames],
                    Origin = AgentDefinitionOrigin.Code,
                });
            };
        });

        // The assertions outlive the host: everything they read was copied out of the store.
        return (await host.RunAsync(AgentName, "use the tool"), observed);
    }

    [Fact]
    public async Task A_generated_tool_sees_the_scope_of_its_own_call_and_the_scope_closes_afterwards()
    {
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("ledger_lookup", new { entryId = "E-1" })
            .EchoesLastToolResult();

        var (run, observed) = await RunAsync(model, ["ledger_lookup"]);

        run.ShouldHaveCompleted();
        run.ShouldHaveCalledTool("ledger_lookup", times: 1);

        // The target was built from a REAL provider: with the empty provider the agent framework supplies, building
        // it would have failed on the ledger it asks for.
        var ledger = observed.Ledgers.ShouldHaveSingleItem();
        run.ToolInvocations.ShouldHaveSingleItem().Succeeded.ShouldBeTrue(run.ToolInvocations[0].Error);
        run.ShouldHaveOutputContaining($"E-1 via {ledger.Id}");
        ledger.Disposed.ShouldBeTrue("the scope closes as soon as the call ends");
    }

    [Fact]
    public async Task Two_sequential_calls_in_one_run_each_get_a_target_of_their_own()
    {
        var model = new FakeModelProvider("scoped-model")
            .CallsTools(("ledger_lookup", new { entryId = "E-1" }), ("ledger_lookup", new { entryId = "E-2" }))
            .RespondsWith("done");

        var (run, observed) = await RunAsync(model, ["ledger_lookup"]);

        run.ShouldHaveCompleted();
        run.ShouldHaveCalledTool("ledger_lookup", times: 2);

        var ledgers = observed.Ledgers.ToArray();
        ledgers.Length.ShouldBe(2);
        ledgers[0].Id.ShouldNotBe(ledgers[1].Id);
        ledgers.ShouldAllBe(static ledger => ledger.Disposed);
    }

    [Fact]
    public async Task Two_concurrent_calls_of_one_tool_never_share_a_scope_or_a_target()
    {
        // Neither call can finish before the other has built its own target and reached the gate, so the two
        // scopes are open at the same moment without any delay to make them so.
        var model = new FakeModelProvider("scoped-model")
            .CallsTools(("rendezvous", null), ("rendezvous", null))
            .RespondsWith("done");

        var (run, observed) = await RunAsync(
            model,
            ["rendezvous"],
            services => services.AddSingleton(new RendezvousGate(2)),
            toolLoop: new ToolLoopSettings { AllowConcurrentToolCalls = true });

        run.ShouldHaveCompleted();
        run.ShouldHaveCalledTool("rendezvous", times: 2);

        var ledgers = observed.Ledgers.ToArray();
        ledgers.Length.ShouldBe(2);
        ledgers[0].Id.ShouldNotBe(ledgers[1].Id);
        ledgers.ShouldAllBe(static ledger => ledger.Disposed);

        // Each call's own target reported the ledger of ITS scope, and both reports came back to the model.
        run.ToolInvocations.Select(static invocation => invocation.Result).ShouldAllBe(static result => result != null && result.Contains("False", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_target_the_container_holds_is_the_one_a_run_calls()
    {
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("registered_origin")
            .EchoesLastToolResult();

        var (run, _) = await RunAsync(
            model,
            ["registered_origin"],
            services => services.AddScoped(static provider => new RegisteredTools(provider.GetRequiredService<ScopedLedger>()) { Origin = "resolved from the container" }));

        run.ShouldHaveCompleted();
        run.ShouldHaveOutputContaining("resolved from the container");
    }

    [Fact]
    public async Task A_target_the_container_does_not_hold_is_built_from_the_scope_and_released_after_the_call()
    {
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("disposable_ping")
            .EchoesLastToolResult();

        var (run, observed) = await RunAsync(model, ["disposable_ping"]);

        run.ShouldHaveCompleted();
        run.ShouldHaveOutputContaining("pong");
        observed.TargetsBuilt.ShouldBe(1);
        observed.TargetsReleased.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_that_cannot_be_built_is_a_failed_tool_call_and_the_run_carries_on()
    {
        // The constructor asks for a service nothing registers. The failure belongs to the call: the model reads it
        // as the tool's result and the run is not lost.
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("unbuildable")
            .EchoesLastToolResult();

        var (run, _) = await RunAsync(model, ["unbuildable"]);

        run.ShouldHaveCompleted();

        var invocation = run.ToolInvocations.ShouldHaveSingleItem();
        invocation.Succeeded.ShouldBeFalse();
        invocation.Error.ShouldNotBeNull().ShouldContain(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task A_denied_call_never_builds_the_target()
    {
        // Authorization sits outside the scope wrapper: a call the caller may not make costs no target.
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("guarded")
            .RespondsWith("done");

        var (run, observed) = await RunAsync(
            model,
            ["guarded"],
            services => services.AddSingleton<IToolAuthorizationHandler>(new DenyingHandler("not for you")));

        run.ShouldHaveCompleted();
        observed.TargetsBuilt.ShouldBe(0);
        run.ToolInvocations.ShouldHaveSingleItem().AuthorizationDenied.ShouldBeTrue();
    }

    [Fact]
    public async Task A_call_the_argument_validator_refuses_never_builds_the_target()
    {
        // Validation sits outside the scope wrapper, like authorization: a refused call costs no target. The
        // control below runs the same tool with a validator that accepts, so a zero here can fail.
        var refused = new FakeModelProvider("scoped-model")
            .CallsTool("validated")
            .RespondsWith("done");

        var (refusedRun, refusedObserved) = await RunAsync(
            refused,
            ["validated"],
            services => services.AddSingleton<IToolArgumentsValidator>(new RefusingValidator(accept: false)));

        refusedRun.ShouldHaveCompleted();
        refusedObserved.TargetsBuilt.ShouldBe(0);
        refusedRun.ToolInvocations.ShouldHaveSingleItem().Succeeded.ShouldBeFalse();

        var accepted = new FakeModelProvider("scoped-model")
            .CallsTool("validated")
            .RespondsWith("done");

        var (acceptedRun, acceptedObserved) = await RunAsync(
            accepted,
            ["validated"],
            services => services.AddSingleton<IToolArgumentsValidator>(new RefusingValidator(accept: true)));

        acceptedRun.ShouldHaveCompleted();
        acceptedObserved.TargetsBuilt.ShouldBe(1);
    }

    [Fact]
    public async Task A_call_that_needs_approval_stops_at_the_approval_layer_before_the_target_is_built()
    {
        var model = new FakeModelProvider("scoped-model")
            .CallsTool("needs_approval")
            .RespondsWith("done");

        var (run, observed) = await RunAsync(model, ["needs_approval"]);

        // The test host's run has no session, so the pending approval cannot be answered and the run fails with
        // that reason. What matters here is where the call stopped: at the approval layer, outside the scope
        // wrapper, before anything was built.
        run.Record.Status.ShouldBe(RunStatus.Failed);
        run.Record.Error.ShouldNotBeNull().Type.ShouldBe("approval_unanswerable");
        observed.TargetsBuilt.ShouldBe(0);
        run.ShouldNotHaveCalledTool("needs_approval");
    }

    /// <summary>The singleton every test reads back after the run: what the tool classes did.</summary>
    internal sealed class Observed
    {
        private int _targetsBuilt;
        private int _targetsReleased;

        public ConcurrentQueue<ScopedLedger> Ledgers { get; } = new();

        public int TargetsBuilt => Volatile.Read(ref _targetsBuilt);

        public int TargetsReleased => Volatile.Read(ref _targetsReleased);

        public void Built() => Interlocked.Increment(ref _targetsBuilt);

        public void Released() => Interlocked.Increment(ref _targetsReleased);
    }

    /// <summary>A scoped dependency whose identity and disposal can be read from outside its scope.</summary>
    internal sealed class ScopedLedger : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    internal sealed class RendezvousGate(int parties)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == parties)
            {
                _all.SetResult();
            }

            return _all.Task;
        }
    }

    internal interface IUnregisteredService;

    private sealed class RefusingValidator(bool accept) : IToolArgumentsValidator
    {
        public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
            ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(accept ? ToolArgumentsValidationResult.Valid : ToolArgumentsValidationResult.Invalid("not these arguments"));
    }

    private sealed class DenyingHandler(string reason) : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(
            ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Deny(reason));
    }
}

/// <summary>A target the generated code builds: its constructor takes a scoped dependency.</summary>
internal sealed class LedgerTools(GeneratedScopedToolTests.ScopedLedger ledger)
{
    [TraconTool("ledger_lookup", "Looks an entry up in the ledger of this call.")]
    public string Lookup([Description("The entry id.")] string entryId) => $"{entryId} via {ledger.Id}";
}

/// <summary>A target two overlapping calls each build for themselves.</summary>
internal sealed class RendezvousTools(GeneratedScopedToolTests.ScopedLedger ledger, GeneratedScopedToolTests.RendezvousGate gate)
{
    [TraconTool("rendezvous", "Waits for the other call, then reports its own ledger.")]
    public async Task<string> HoldAsync()
    {
        await gate.ArriveAsync();

        return $"{ledger.Id}|{ledger.Disposed}";
    }
}

/// <summary>A target a test registers in the container, so the generated code finds it there.</summary>
internal sealed class RegisteredTools(GeneratedScopedToolTests.ScopedLedger ledger)
{
    public string Origin { get; init; } = "built by the generated code";

    [TraconTool("registered_origin", "Reports how this object was made.")]
    public string WhereFrom() => $"{Origin} ({ledger.Id})";
}

/// <summary>A target with something to release, built by the generated code and so released by it.</summary>
internal sealed class DisposableTools : IDisposable
{
    private readonly GeneratedScopedToolTests.Observed _observed;

    public DisposableTools(GeneratedScopedToolTests.Observed observed)
    {
        _observed = observed;
        observed.Built();
    }

    public void Dispose() => _observed.Released();

    [TraconTool("disposable_ping", "Answers pong.")]
    public string Ping() => "pong";
}

/// <summary>A target whose constructor needs a service nothing registers.</summary>
internal sealed class UnbuildableTools(GeneratedScopedToolTests.IUnregisteredService service)
{
    [TraconTool("unbuildable", "Needs a service that is not there.")]
    public string Get() => service.ToString() ?? string.Empty;
}

/// <summary>A tool that needs a permission; a denying handler refuses the call before the target exists.</summary>
internal sealed class GuardedTools
{
    public GuardedTools(GeneratedScopedToolTests.Observed observed) => observed.Built();

    [TraconTool("guarded", "Needs a permission.", RequiredPermission = "ledger.read")]
    public string Get() => "ran";
}

/// <summary>A tool an argument validator can refuse; the target is not built for a refused call.</summary>
internal sealed class ValidatedTools
{
    public ValidatedTools(GeneratedScopedToolTests.Observed observed) => observed.Built();

    [TraconTool("validated", "Has its arguments validated.")]
    public string Get() => "ran";
}

/// <summary>A tool that waits for a person's approval; the target is not built while it waits.</summary>
internal sealed class ApprovalTools
{
    public ApprovalTools(GeneratedScopedToolTests.Observed observed) => observed.Built();

    [TraconTool("needs_approval", "Needs a person's approval.", RequiresApproval = true)]
    public string Get() => "ran";
}
