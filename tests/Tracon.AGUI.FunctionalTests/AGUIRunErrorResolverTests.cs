using System.Net;
using AGUI.Abstractions;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// The host's own code decides what a <c>RUN_ERROR</c> says (<see cref="TraconAGUIOptions.ResolveRunError"/>).
/// </summary>
/// <remarks>
/// The event is written after the status line, inside the SSE stream, so each claim crosses the HTTP boundary and is a
/// functional test.
/// </remarks>
public sealed class AGUIRunErrorResolverTests
{
    private const string FailingAgent = "failing-agent";
    private const string FailingModel = "failing-model";
    private const string GuardedAgent = "guarded-agent";
    private const string Marker = "BLOCK-ME";
    private const string GuardReason = "Your message is too long. Please write a shorter one.";

    [Fact]
    public async Task A_provider_failure_carries_the_resolvers_code_and_message_and_the_resolver_sees_the_failure()
    {
        AGUIRunErrorContext? seen = null;

        await using var host = await StartAsync((error, _) =>
        {
            seen = error;

            return ValueTask.FromResult<AGUIRunError?>(new AGUIRunError { Code = "model_unavailable", Message = "The assistant cannot answer right now." });
        });

        var response = await host.RunAsync(FailingAgent, AGUIInputs.User("t-provider", "hello"));

        response.Status.ShouldBe(HttpStatusCode.OK);
        var error = response.Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        error.Code.ShouldBe("model_unavailable");
        error.Message.ShouldBe("The assistant cannot answer right now.");
        response.Body.ShouldNotContain(FailingModel, Case.Sensitive, "the provider's name is the resolver's to show, and it chose not to");

        seen.ShouldNotBeNull();
        seen.ErrorType.ShouldBe(TraconErrorTypes.UpstreamError);
        seen.Exception.ShouldBeOfType<ProviderInvocationException>();
        seen.Code.ShouldBe("ProviderInvocationException");
        seen.Message.ShouldContain(FailingModel, Case.Sensitive);
        seen.AgentName.ShouldBe(FailingAgent);
        seen.ThreadId.ShouldBe("t-provider");
        var record = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { SessionId = "t-provider" }, TestContext.Current.CancellationToken);
        seen.RunId.ShouldBe(record.ShouldHaveSingleItem().Id);
        seen.CorrelationId.ShouldNotBeNullOrWhiteSpace();
        host.Logs.Lines.ShouldContain(line => line.Contains($"(ref: {seen.CorrelationId})", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_guard_refusal_reaches_the_resolver_with_the_guards_own_reason()
    {
        await using var host = await StartAsync((error, _) => ValueTask.FromResult<AGUIRunError?>(
            error.Exception is TraconContentBlockedException blocked
                ? new AGUIRunError { Code = error.ErrorType, Message = blocked.Reason }
                : null));

        var response = await host.RunAsync(GuardedAgent, AGUIInputs.User("t-guard", $"please {Marker} now"));

        var error = response.Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        error.Code.ShouldBe(TraconErrorTypes.ContentBlocked);
        error.Message.ShouldBe(GuardReason, "the reason alone, without Tracon's sentences around it");
        response.Body.ShouldNotContain(Marker, Case.Sensitive);
    }

    [Fact]
    public async Task Without_a_resolver_a_guard_refusal_keeps_tracons_own_text_with_the_reason_inside_it()
    {
        await using var host = await StartAsync(resolveRunError: null);

        var response = await host.RunAsync(GuardedAgent, AGUIInputs.User("t-default", $"please {Marker} now"));

        var error = response.Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        error.Code.ShouldBe(nameof(TraconContentBlockedException));
        error.Message.ShouldStartWith("Content was blocked by the 'marker' guard", Case.Sensitive);
        error.Message.ShouldContain(GuardReason, Case.Sensitive);
    }

    [Fact]
    public async Task A_null_result_and_a_blank_field_keep_tracons_value_for_that_field()
    {
        var calls = 0;

        await using var host = await StartAsync((_, _) => ValueTask.FromResult<AGUIRunError?>(
            Interlocked.Increment(ref calls) == 1 ? null : new AGUIRunError { Code = "model_unavailable", Message = "  " }));

        var first = (await host.RunAsync(FailingAgent, AGUIInputs.User("t-null", "hello"))).Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        first.Code.ShouldBe("ProviderInvocationException");
        first.Message.ShouldContain(FailingModel, Case.Sensitive);

        var second = (await host.RunAsync(FailingAgent, AGUIInputs.User("t-blank", "hello"))).Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        second.Code.ShouldBe("model_unavailable");
        second.Message.ShouldContain(FailingModel, Case.Sensitive, "a blank message is Tracon's message");
    }

    [Fact]
    public async Task A_blank_code_keeps_tracons_code_and_the_resolvers_message_goes_out()
    {
        await using var host = await StartAsync(static (_, _) => ValueTask.FromResult<AGUIRunError?>(
            new AGUIRunError { Code = " ", Message = "The assistant cannot answer right now." }));

        var error = (await host.RunAsync(FailingAgent, AGUIInputs.User("t-blank-code", "hello"))).Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        error.Code.ShouldBe("ProviderInvocationException", "a blank code is Tracon's code");
        error.Message.ShouldBe("The assistant cannot answer right now.");
    }

    [Fact]
    public async Task A_resolver_that_throws_still_ends_the_stream_with_tracons_RUN_ERROR_and_is_logged()
    {
        const string Canary = "CANARY-RUN-ERROR-RESOLVER-4471";

        await using var host = await StartAsync(static (_, _) => throw new InvalidOperationException(Canary));

        var response = await host.RunAsync(FailingAgent, AGUIInputs.User("t-throw", "hello"));

        var error = response.Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();
        error.Code.ShouldBe("ProviderInvocationException");
        response.Body.ShouldNotContain(Canary, Case.Sensitive);
        host.Logs.Lines.ShouldContain(line =>
            line.StartsWith("Error", StringComparison.Ordinal) && line.Contains("RUN_ERROR resolver", StringComparison.Ordinal));
    }

    private static Task<AGUITestHost> StartAsync(Func<AGUIRunErrorContext, CancellationToken, ValueTask<AGUIRunError?>>? resolveRunError)
        => AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FailingModelProvider(FailingModel, "connect to the provider refused"))
                .AddAgent(TestAgents.Definition(FailingAgent, FailingModel))
                .AddModelProvider(new FakeModelProvider("guarded-model").RespondsWith("never"))
                .AddAgent(TestAgents.Definition(GuardedAgent, "guarded-model")),
            configureServices: static services => services.AddSingleton<IContentGuard>(new MarkerGuard()),
            configureAGUI: options => options.ResolveRunError = resolveRunError);

    private sealed class MarkerGuard : IContentGuard
    {
        public string Name => "marker";

        public ValueTask<ContentGuardResult> InspectAsync(ContentGuardContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(
                context.Text.Contains(Marker, StringComparison.Ordinal)
                    ? ContentGuardResult.Block("too-long", GuardReason)
                    : ContentGuardResult.Allow);
    }
}
