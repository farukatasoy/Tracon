using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What an <see cref="IVoiceSessionObserver"/> is told when a conversation Tracon runs ends, and what it cannot do to the
/// conversation's end.
/// </summary>
/// <remarks>
/// <para>
/// These run on Kestrel, as <see cref="VoiceConversationEndOrderTests"/> does, and the order of the server's steps is read
/// there. The observers' budget is the clock's: a hung observer is cut by moving the clock past it.
/// </para>
/// </remarks>
public sealed class VoiceSessionObserverTests
{
    [Fact]
    public async Task An_observer_is_called_once_with_the_record_the_store_holds()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var host = await StartAsync(store, [observer]);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("ended");
        (await client.ReceiveAsync()).ShouldBeNull();

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);

        // The slot goes back when the handler returns, and the handler returns after the observers: once it is back, the
        // observer has had every chance to be called a second time.
        await WaitUntil.TrueAsync(() => host.Limiter.CountFor("default") == 0, "the connection slot to be released");

        var told = observer.Calls.ShouldHaveSingleItem();

        told.RecordSaved.ShouldBeTrue();
        told.Record.ShouldBe(store.Records.ShouldHaveSingleItem());
        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Agent);
        told.Record.EndedAt.ShouldNotBeNull();
        told.Record.Turns.ShouldBe(1);
        told.Record.TenantId.ShouldBe("default");
        told.Record.SessionId.ShouldBe("session-1");
        told.Record.AgentName.ShouldBe(KestrelVoiceHost.Agent);
    }

    [Fact]
    public async Task Every_observer_is_called_and_one_that_throws_changes_nothing()
    {
        var logs = new RecordingLoggerProvider();
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var failing = new RecordingVoiceSessionObserver("failing") { Throws = new InvalidOperationException("an observer's own failure") };
        var healthy = new RecordingVoiceSessionObserver("healthy");

        await using var host = await StartAsync(store, [failing, healthy], logs);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        await KestrelVoiceHost.SpeakAsync(client);
        await client.WaitForAsync("ended");

        // The close the client reads is the one it was owed, whatever the observers do afterwards.
        (await client.ReceiveAsync()).ShouldBeNull();
        client.CloseStatus.ShouldBe(WebSocketCloseStatus.NormalClosure);
        client.CloseDescription.ShouldBe("The conversation was ended by the agent.");

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => host.Limiter.CountFor("default") == 0, "the connection slot to be released");

        failing.Calls.ShouldHaveSingleItem();
        healthy.Calls.ShouldHaveSingleItem().RecordSaved.ShouldBeTrue();
        store.Records.ShouldHaveSingleItem().EndReason.ShouldBe(VoiceSessionEndReason.Agent);

        // The failure is in the log and names the observer.
        logs.AllText.ShouldContain("Voice session observer RecordingVoiceSessionObserver failed", Case.Sensitive);
        logs.AllText.ShouldContain("an observer's own failure", Case.Sensitive);
    }

    [Fact]
    public async Task A_hung_observer_does_not_hold_the_client_and_is_cut_at_the_budget_without_hurting_the_others()
    {
        var logs = new RecordingLoggerProvider();
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var hung = new RecordingVoiceSessionObserver("hung") { Hangs = true };
        var healthy = new RecordingVoiceSessionObserver("healthy");

        await using var host = await StartAsync(store, [hung, healthy], logs);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        try
        {
            await KestrelVoiceHost.SpeakAsync(client);
            await client.WaitForAsync("ended");

            // The client has its close while the observer is still running: the observers are told after the socket is closed.
            // The bound only turns a close that never comes (an observer that holds it) into a failure instead of a hang.
            (await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeNull();
            client.CloseStatus.ShouldBe(WebSocketCloseStatus.NormalClosure);

            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
            await hung.EnteredAsync();
            await healthy.EnteredAsync();

            // The budget is armed and has not passed: the observer is still running and the tenant's slot is still taken.
            await host.WaitForTimerAsync(VoiceSessionRecorder.ObserverBudget);
            hung.TokenCancelled.IsCompleted.ShouldBeFalse();
            host.Limiter.CountFor("default").ShouldBe(1);

            host.Clock.Advance(VoiceSessionRecorder.ObserverBudget);

            // Its token fell, the handler returned and the slot went back.
            await hung.TokenCancelled;
            await WaitUntil.TrueAsync(() => host.Limiter.CountFor("default") == 0, "the connection slot to be released");

            healthy.Calls.ShouldHaveSingleItem();
            logs.AllText.ShouldContain("Voice session observer RecordingVoiceSessionObserver did not return within", Case.Sensitive);
        }
        finally
        {
            // Only a failing run needs this: the hung observer waits for its budget, and a client or a host that cannot close
            // while it holds the connection would hang the run instead of reporting the failure.
            host.Clock.Advance(VoiceSessionRecorder.ObserverBudget);
        }
    }

    [Fact]
    public async Task A_client_that_drops_the_connection_does_not_cancel_the_observers()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var host = await StartAsync(store, [observer]);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        socket.Abort();

        await observer.EnteredAsync();

        // The observers' token is their own and not the request's, which the dropped connection has cancelled.
        observer.TokenWasCancelledOnEntry.ShouldBeFalse();
        observer.Calls.ShouldHaveSingleItem().Record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
    }

    [Fact]
    public async Task A_host_that_stops_tells_the_observers_and_a_hung_one_does_not_hold_the_stop_past_its_budget()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var hung = new RecordingVoiceSessionObserver("hung") { Hangs = true };
        var healthy = new RecordingVoiceSessionObserver("healthy");

        await using var host = await StartAsync(store, [hung, healthy]);
        var (socket, client) = await host.ConnectAsync();

        await using var _ = client;

        try
        {
            var stopping = host.StopAsync();

            (await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken))
                .ShouldBeNull("the server closes the conversation when the host stops");
            client.CloseDescription.ShouldBe("The server is shutting down.");

            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
            await hung.EnteredAsync();

            // The stop waits for the open conversations, and the hung observer is part of one: it is held for the budget and
            // no longer.
            await host.WaitForTimerAsync(VoiceSessionRecorder.ObserverBudget);
            stopping.IsCompleted.ShouldBeFalse();

            host.Clock.Advance(VoiceSessionRecorder.ObserverBudget);

            await stopping.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            healthy.Calls.ShouldHaveSingleItem().Record.EndReason.ShouldBe(VoiceSessionEndReason.ServerShutdown);
            hung.Calls.ShouldHaveSingleItem().Record.EndReason.ShouldBe(VoiceSessionEndReason.ServerShutdown);
        }
        finally
        {
            // Only a failing run needs this; see the test above.
            host.Clock.Advance(VoiceSessionRecorder.ObserverBudget);
        }
    }

    [Fact]
    public async Task One_observer_serves_the_connections_that_end_at_the_same_time_once_for_each()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var host = await StartAsync(store, [observer]);

        var (firstSocket, first) = await host.ConnectAsync("session-a");
        var (secondSocket, second) = await host.ConnectAsync("session-b");

        await using var _ = first;
        await using var __ = second;

        await first.SendControlAsync(new { type = "stop" });
        await second.SendControlAsync(new { type = "stop" });

        (await first.ReceiveAsync()).ShouldBeNull();
        (await second.ReceiveAsync()).ShouldBeNull();

        await firstSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await secondSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", TestContext.Current.CancellationToken);
        await WaitUntil.TrueAsync(() => host.Limiter.CountFor("default") == 0, "both connection slots to be released");

        observer.Calls.Select(static call => call.Record.SessionId).Order(StringComparer.Ordinal)
            .ShouldBe(["session-a", "session-b"]);
    }

    private static Task<KestrelVoiceHost> StartAsync(
        LoggingVoiceSessionStore store,
        IReadOnlyList<IVoiceSessionObserver> observers,
        RecordingLoggerProvider? logs = null)
        => KestrelVoiceHost.StartAsync(
            agentEnds: true,
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IVoiceSessionStore>(store));

                foreach (var observer in observers)
                {
                    services.AddSingleton(observer);
                }

                if (logs is not null)
                {
                    services.AddLogging(builder => builder.AddProvider(logs));
                }
            });
}
