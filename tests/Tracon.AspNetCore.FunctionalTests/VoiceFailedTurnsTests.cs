using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The failed turns of a voice conversation: a turn, or the opening, that a provider failure ended with an <c>error</c>
/// frame is counted on the record, while the connection stays open and the user can speak again.
/// </summary>
/// <remarks>
/// A failed turn sends <c>error</c> and <c>done</c> and keeps the connection, so the record's end reason is how the client
/// left, usually <c>Client</c>. Without the count, an observer that evaluates a conversation from its closing record could
/// not tell a conversation the user finished from one a provider failure cut short.
/// </remarks>
public sealed class VoiceFailedTurnsTests
{
    [Fact]
    public async Task A_greeting_that_cannot_be_spoken_is_a_failed_turn_and_the_conversation_goes_on()
    {
        await using var host = await KestrelVoiceHost.StartAsync(
            resolve: static (_, _) => ValueTask.FromResult<VoiceConnectionSettings?>(new VoiceConnectionSettings { Greeting = "Welcome." }));
        host.Voice.FailSynthesis = true;

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        (await client.WaitForAsync("error")).Text("message").ShouldNotBeNull().ShouldNotContain("could not be reached", Case.Insensitive);
        (await client.WaitForAsync("done")).Json!.Value.GetProperty("turn").GetInt32().ShouldBe(0);

        host.Voice.FailSynthesis = false;

        await KestrelVoiceHost.SpeakAsync(client);
        (await client.WaitForAsync("done")).Json!.Value.GetProperty("turn").GetInt32().ShouldBe(1);

        await client.SendControlAsync(new { type = "stop" });

        var record = await host.WaitForRecordAsync();

        record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
        record.Turns.ShouldBe(1);
        record.FailedTurns.ShouldBe(1, "the opening failed");
    }

    [Fact]
    public async Task A_turn_whose_transcription_fails_is_counted_once_and_the_next_turn_runs()
    {
        await using var host = await KestrelVoiceHost.StartAsync();
        host.Voice.FailTranscription = true;

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        var frames = new List<VoiceEvent>();
        await client.WaitForAsync("done", frames);
        frames.ShouldContain(static frame => frame.Type == "error");

        host.Voice.FailTranscription = false;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("done");

        await client.SendControlAsync(new { type = "stop" });

        var record = await host.WaitForRecordAsync();

        record.Turns.ShouldBe(2, "a failed turn is still a turn the user spoke");
        record.FailedTurns.ShouldBe(1);
        record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
    }

    [Fact]
    public async Task A_turn_the_client_cuts_off_is_not_a_failed_turn()
    {
        await using var host = await KestrelVoiceHost.StartAsync();
        host.Voice.HoldSynthesis = true;

        var (_, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("audioStart");

        await client.SendControlAsync(new { type = "cancel" });
        (await client.WaitForAsync("done")).Flag("cancelled").ShouldBe(true);

        await client.SendControlAsync(new { type = "stop" });

        var record = await host.WaitForRecordAsync();

        record.FailedTurns.ShouldBe(0, "a cut-off turn is the user's choice, not a failure");
    }

    [Fact]
    public async Task The_observer_reads_the_failed_turns_from_the_closing_record()
    {
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var host = await KestrelVoiceHost.StartAsync(
            configureServices: services => services.AddSingleton<IVoiceSessionObserver>(observer));
        host.Voice.FailTranscription = true;

        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("done");

        // The client leaves: the connection ends with the client's own close, as a browser tab that is closed does.
        await socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);

        var calls = await WaitUntil.ValueAsync(
            () => Task.FromResult(observer.Calls),
            static found => found.Count > 0,
            "the observer to be told");

        var told = calls.ShouldHaveSingleItem();

        told.Record.FailedTurns.ShouldBe(1);
        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
    }
}
