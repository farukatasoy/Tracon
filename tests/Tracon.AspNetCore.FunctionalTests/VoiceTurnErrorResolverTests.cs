using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The host's own code decides what the <c>error</c> frame of a failed voice turn says
/// (<see cref="VoiceConversationOptions.ResolveTurnError"/>).
/// </summary>
/// <remarks>
/// The frame crosses the WebSocket, so each claim is measured on a real Kestrel socket.
/// </remarks>
public sealed class VoiceTurnErrorResolverTests
{
    private const string Friendly = "The assistant cannot answer right now.";

    [Fact]
    public async Task A_model_failure_carries_the_resolvers_code_and_message_and_the_resolver_sees_the_failure()
    {
        VoiceTurnErrorContext? seen = null;
        var logs = new RecordingLoggerProvider();

        await using var host = await KestrelVoiceHost.StartAsync(
            configure: options => options.ResolveTurnError = (error, _) =>
            {
                seen = error;

                return ValueTask.FromResult<VoiceTurnError?>(new VoiceTurnError { Code = "model_unavailable", Message = Friendly });
            },
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs),
            modelFails: true);

        var (_, client) = await host.ConnectAsync("session-resolved");

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        var started = await client.WaitForAsync("runStarted");
        var frame = await client.WaitForAsync("error");

        frame.Text("code").ShouldBe("model_unavailable");
        frame.Text("message").ShouldBe(Friendly);
        frame.Json!.Value.GetRawText().ShouldNotContain("voice-script", Case.Insensitive, "the provider's name is the resolver's to show, and it chose not to");

        seen.ShouldNotBeNull();
        seen.ErrorType.ShouldBe(TraconErrorTypes.UpstreamError);
        seen.Exception.ShouldBeOfType<ProviderInvocationException>();
        seen.Code.ShouldBe(TraconErrorTypes.UpstreamError);
        seen.Message.ShouldContain("voice-script", Case.Sensitive, "Tracon's own text names the provider binding");
        seen.AgentName.ShouldBe(KestrelVoiceHost.Agent);
        seen.SessionId.ShouldBe("session-resolved");
        seen.IsOpening.ShouldBeFalse();
        seen.RunId.ShouldBe(Guid.Parse(started.Text("runId")!));
        seen.CorrelationId.ShouldNotBeNullOrWhiteSpace();
        logs.Entries.ShouldContain(line => line.Contains($"(ref: {seen.CorrelationId})", StringComparison.Ordinal));

        await client.SendControlAsync(new { type = "stop" });
        seen.TenantId.ShouldBe((await host.WaitForRecordAsync()).TenantId, "the context carries the connection's own tenant");
    }

    [Fact]
    public async Task Without_a_resolver_the_frame_keeps_tracons_message_and_carries_the_stable_code()
    {
        await using var host = await KestrelVoiceHost.StartAsync(modelFails: true);

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        var frame = await client.WaitForAsync("error");

        frame.Text("code").ShouldBe(TraconErrorTypes.UpstreamError);
        frame.Text("message").ShouldNotBeNull().ShouldContain("voice-script", Case.Sensitive, "the default text is unchanged");
        frame.Json!.Value.GetRawText().ShouldNotContain(OutageModelProvider.OutageText, Case.Sensitive);
    }

    [Fact]
    public async Task An_opening_that_cannot_be_spoken_reaches_the_resolver_as_the_opening_without_a_run()
    {
        VoiceTurnErrorContext? seen = null;

        await using var host = await KestrelVoiceHost.StartAsync(
            configure: options => options.ResolveTurnError = (error, _) =>
            {
                seen = error;

                return ValueTask.FromResult<VoiceTurnError?>(new VoiceTurnError { Message = Friendly });
            },
            resolve: static (_, _) => ValueTask.FromResult<VoiceConnectionSettings?>(new VoiceConnectionSettings { Greeting = "Welcome." }));
        host.Voice.FailSynthesis = true;

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        var frame = await client.WaitForAsync("error");

        frame.Text("message").ShouldBe(Friendly);
        frame.Text("code").ShouldBe(seen.ShouldNotBeNull().Code, "a blank code is Tracon's code");
        seen.IsOpening.ShouldBeTrue();
        seen.RunId.ShouldBeNull("a greeting is not a run");
    }

    [Fact]
    public async Task A_null_result_and_a_blank_field_keep_tracons_value_for_that_field()
    {
        var calls = 0;

        await using var host = await KestrelVoiceHost.StartAsync(
            configure: options => options.ResolveTurnError = (_, _) => ValueTask.FromResult<VoiceTurnError?>(
                Interlocked.Increment(ref calls) == 1 ? null : new VoiceTurnError { Code = "model_unavailable", Message = "  " }),
            modelFails: true);

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        var first = await client.WaitForAsync("error");
        await client.WaitForAsync("done");

        first.Text("code").ShouldBe(TraconErrorTypes.UpstreamError);
        first.Text("message").ShouldNotBeNull().ShouldContain("voice-script", Case.Sensitive);

        await KestrelVoiceHost.SpeakAsync(client);
        var second = await client.WaitForAsync("error");

        second.Text("code").ShouldBe("model_unavailable");
        second.Text("message").ShouldNotBeNull().ShouldContain("voice-script", Case.Sensitive, "a blank message is Tracon's message");
    }

    [Fact]
    public async Task A_resolver_that_throws_leaves_tracons_frame_is_logged_and_the_conversation_goes_on()
    {
        const string Canary = "CANARY-VOICE-TURN-ERROR-RESOLVER-5527";
        var logs = new RecordingLoggerProvider();

        await using var host = await KestrelVoiceHost.StartAsync(
            configure: static options => options.ResolveTurnError = static (_, _) => throw new InvalidOperationException(Canary),
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs),
            modelFails: true);

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        var frame = await client.WaitForAsync("error");

        frame.Text("code").ShouldBe(TraconErrorTypes.UpstreamError);
        frame.Text("message").ShouldNotBeNull().ShouldContain("voice-script", Case.Sensitive, "Tracon's own message");
        frame.Json!.Value.GetRawText().ShouldNotContain(Canary, Case.Sensitive);
        (await client.WaitForAsync("done")).Json!.Value.GetProperty("turn").GetInt32().ShouldBe(1);
        logs.Entries.ShouldContain(line =>
            line.StartsWith("Error", StringComparison.Ordinal) && line.Contains("turn error resolver failed", StringComparison.Ordinal));

        await KestrelVoiceHost.SpeakAsync(client);
        (await client.WaitForAsync("done")).Json!.Value.GetProperty("turn").GetInt32().ShouldBe(2, "the next turn runs");
    }

    [Fact]
    public async Task A_client_that_leaves_while_the_resolver_runs_cancels_it_and_that_is_not_logged_as_a_failure()
    {
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new RecordingLoggerProvider();

        await using var host = await KestrelVoiceHost.StartAsync(
            configure: options => options.ResolveTurnError = async (_, cancellationToken) =>
            {
                called.TrySetResult();

                try
                {
                    await new TaskCompletionSource().Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }

                return null;
            },
            configureServices: services => services.AddSingleton<ILoggerProvider>(logs),
            modelFails: true);

        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await called.Task.WaitAsync(TestContext.Current.CancellationToken);

        socket.Abort();

        await cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
        await host.WaitForRecordAsync();

        logs.Entries.ShouldNotContain(line => line.Contains("turn error resolver failed", StringComparison.Ordinal));
    }
}
