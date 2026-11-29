using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The order a voice conversation ends in: the record is written before the client is told, the client is told before the
/// socket closes, and the host's observers hear of it last.
/// </summary>
/// <remarks>
/// <para>
/// 🚨 The order is read on the server's side (<see cref="VoiceServerEventLog"/>), not from what a client receives. A client
/// reads whatever the server has sent "some time" before it looks, so a record written a moment after <c>ended</c> and one
/// written before it look the same from the client's chair; the log of the server's own steps tells them apart. These run on
/// Kestrel for the reason <see cref="VoiceSocketLifetimeTests"/> gives.
/// </para>
/// <para>
/// Time is the clock's: the limit that ends a conversation is reached by moving the clock, never by waiting for it.
/// </para>
/// </remarks>
public sealed class VoiceConversationEndOrderTests
{
    [Fact]
    public async Task When_the_agent_ends_the_conversation_the_record_is_written_before_ended_and_the_close()
    {
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(log, store, [observer], agentEnds: true);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        (await client.WaitForAsync("ended")).Text("reason").ShouldBe("agent");

        // The record is already there by the time the client has read `ended`: the order below says the server wrote it first.
        store.Records.ShouldHaveSingleItem().EndReason.ShouldBe(VoiceSessionEndReason.Agent);

        (await client.ReceiveAsync()).ShouldBeNull();
        client.CloseDescription.ShouldBe("The conversation was ended by the agent.");

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["frame:done", "store:Agent", "frame:ended:agent", "close", "observer:observer:Agent"]);
    }

    [Fact]
    public async Task The_ended_frame_waits_until_the_record_write_has_finished()
    {
        // A store that only STARTED the write is not a record in the store: the frame must wait for the write to finish, which
        // is not the same as waiting for it to begin, and a log that notes the start cannot tell them apart.
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        store.HoldClosingWrite();

        await using var host = await StartAsync(log, store, [observer], agentEnds: true);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        try
        {
            await KestrelVoiceHost.SpeakAsync(client);
            await store.ClosingWriteEntered.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

            // The write has begun and not finished: the client has been told nothing of the end.
            log.Snapshot().ShouldNotContain(static entry => entry.StartsWith("frame:ended", StringComparison.Ordinal));
        }
        finally
        {
            store.ReleaseClosingWrite();
        }

        (await client.WaitForAsync("ended")).Text("reason").ShouldBe("agent");
        (await client.ReceiveAsync()).ShouldBeNull();

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["frame:done", "store:Agent", "frame:ended:agent", "close", "observer:observer:Agent"]);
    }

    [Fact]
    public async Task When_the_limit_the_host_set_cuts_a_turn_the_record_is_written_between_done_and_ended()
    {
        var limit = TimeSpan.FromSeconds(307);
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(
            log,
            store,
            [observer],
            configure: options => options.IdleTimeout = TimeSpan.FromHours(1),
            resolve: (_, _) => ValueTask.FromResult<VoiceConnectionSettings?>(new VoiceConnectionSettings { MaxDuration = limit }));

        // The synthesis holds, so the turn is still in progress when the limit is reached.
        host.Voice.HoldSynthesis = true;

        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("audioStart");

        await host.WaitForTimerAsync(limit);
        host.Clock.Advance(limit);

        (await client.WaitForAsync("ended")).Text("reason").ShouldBe("duration");
        (await client.ReceiveAsync()).ShouldBeNull();

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["frame:done", "store:DurationLimit", "frame:ended:duration", "close", "observer:observer:DurationLimit"]);
    }

    [Fact]
    public async Task A_conversation_the_client_stops_has_its_record_before_the_close_and_gets_no_ended_frame()
    {
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(log, store, [observer]);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await client.SendControlAsync(new { type = "stop" });

        (await client.ReceiveAsync()).ShouldBeNull();

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["store:Client", "close", "observer:observer:Client"]);
    }

    [Fact]
    public async Task A_global_limit_closes_without_ended_and_still_writes_the_record_first()
    {
        var limit = TimeSpan.FromSeconds(613);
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(
            log,
            store,
            [observer],
            configure: options =>
            {
                options.MaxConnectionDuration = limit;
                options.IdleTimeout = TimeSpan.FromHours(1);
            });

        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await host.WaitForTimerAsync(limit);
        host.Clock.Advance(limit);

        (await client.ReceiveAsync()).ShouldBeNull();

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["store:DurationLimit", "close", "observer:observer:DurationLimit"]);
    }

    [Fact]
    public async Task A_record_that_cannot_be_written_does_not_stop_ended_or_the_close_and_the_observer_is_told()
    {
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log, failing: true);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(log, store, [observer], agentEnds: true);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);

        (await client.WaitForAsync("ended")).Text("reason").ShouldBe("agent");
        (await client.ReceiveAsync()).ShouldBeNull();
        client.CloseStatus.ShouldBe(WebSocketCloseStatus.NormalClosure);
        client.CloseDescription.ShouldBe("The conversation was ended by the agent.");

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await observer.EnteredAsync();

        log.Milestones().ShouldBe(["frame:done", "store-failed:Agent", "frame:ended:agent", "close", "observer:observer:Agent:unsaved"]);

        // The conversation is over whatever the store says, and the observer is told what the record would have held.
        var told = observer.Calls.ShouldHaveSingleItem();

        told.RecordSaved.ShouldBeFalse();
        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Agent);
        store.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_client_that_drops_the_connection_the_moment_it_reads_ended_does_not_change_the_reason()
    {
        var log = new VoiceServerEventLog();
        var store = new LoggingVoiceSessionStore(log);
        var observer = new RecordingVoiceSessionObserver("observer", log);

        await using var host = await StartAsync(log, store, [observer], agentEnds: true);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("ended");

        socket.Abort();

        await observer.EnteredAsync();

        // The first decision stands: the failed read that follows the drop is the client's, and the agent had decided.
        observer.Calls.ShouldHaveSingleItem().Record.EndReason.ShouldBe(VoiceSessionEndReason.Agent);
        store.Records.ShouldHaveSingleItem().EndReason.ShouldBe(VoiceSessionEndReason.Agent);
    }

    private static Task<KestrelVoiceHost> StartAsync(
        VoiceServerEventLog log,
        LoggingVoiceSessionStore store,
        IReadOnlyList<IVoiceSessionObserver> observers,
        bool agentEnds = false,
        Action<VoiceConversationOptions>? configure = null,
        Func<VoiceConnectionRequest, CancellationToken, ValueTask<VoiceConnectionSettings?>>? resolve = null)
        => KestrelVoiceHost.StartAsync(
            configure,
            resolve,
            agentEnds,
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IVoiceSessionStore>(store));

                foreach (var observer in observers)
                {
                    services.AddSingleton(observer);
                }
            },
            configureApp: log.Attach);
}
