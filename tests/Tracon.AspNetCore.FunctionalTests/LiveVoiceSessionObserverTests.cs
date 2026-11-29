using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What an <see cref="IVoiceSessionObserver"/> is told when a provider-hosted live session ends: only the closing record
/// announces anything, once, in the background, and nothing an observer does changes how the session closes or how long a
/// host that closes many sessions takes.
/// </summary>
/// <remarks>
/// <para>
/// A live session writes its record twice: when the provider session opens (no end yet) and when it closes. The first is not
/// an end, so it must not reach an observer; a test that only looked at the close could not tell the two apart.
/// </para>
/// <para>
/// The observers are told in the background, so a test waits for the call (<see cref="RecordingVoiceSessionObserver.EnteredAsync"/>)
/// and then for the notices the recorder still holds (<see cref="VoiceSessionRecorder.DrainQueuedAsync"/>). The budget runs on
/// a clock the test moves; nothing here waits for ten seconds.
/// </para>
/// </remarks>
public sealed class LiveVoiceSessionObserverTests
{
    private const string Agent = "code-agent";
    private const string Sdp = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n";

    [Fact]
    public async Task Only_the_closing_record_calls_the_observers()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [observer]);

        var voiceSessionId = await OpenAsync(host, provider, "session-observed");

        // The record that opens the session is written, and the observers have heard nothing: the session has not ended.
        store.Records.ShouldHaveSingleItem().EndedAt.ShouldBeNull();
        observer.Calls.ShouldBeEmpty();

        await CloseAsync(host, voiceSessionId);
        await DrainAsync(host);

        var told = observer.Calls.ShouldHaveSingleItem();

        told.RecordSaved.ShouldBeTrue();
        told.Record.EndedAt.ShouldNotBeNull();
        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
        told.Record.SessionId.ShouldBe("session-observed");
        told.Record.TenantId.ShouldBe("default");
        told.Record.Provider.ShouldBe("openai");

        // The store holds the same closing record: the observer is told after it was written.
        store.Records[^1].ShouldBe(told.Record);
        store.Records.Count(static record => record.EndedAt is not null).ShouldBe(1);
    }

    [Fact]
    public async Task A_provider_that_closes_the_session_calls_the_observers_with_its_reason()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [observer]);

        await OpenAsync(host, provider, "session-provider-closed");

        // Media flowed, so the provider's close is a provider close and not an abandoned session.
        await provider.SendInputTranscriptAsync(" Hello", 600, 800);
        await provider.SendClosedAsync("provider_shutdown", 42m);

        await observer.EnteredAsync();

        var told = observer.Calls.ShouldHaveSingleItem();

        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Provider);
        told.Record.LiveSeconds.ShouldBe(42m);
        told.RecordSaved.ShouldBeTrue();
    }

    [Fact]
    public async Task A_store_that_cannot_write_the_closing_record_is_reported_to_the_observers_as_not_saved()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog(), failing: true);
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [observer]);

        var voiceSessionId = await OpenAsync(host, provider, "session-unsaved");

        await CloseAsync(host, voiceSessionId);
        await DrainAsync(host);

        var told = observer.Calls.ShouldHaveSingleItem();

        told.RecordSaved.ShouldBeFalse();
        told.Record.EndReason.ShouldBe(VoiceSessionEndReason.Client);
        store.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_observer_that_throws_does_not_fail_the_close_or_hide_the_record_from_the_others()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var failing = new RecordingVoiceSessionObserver("failing") { Throws = new InvalidOperationException("an observer's own failure") };
        var healthy = new RecordingVoiceSessionObserver("healthy");

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [failing, healthy]);

        var voiceSessionId = await OpenAsync(host, provider, "session-observer-fails");

        // The close answers 204 whatever an observer does.
        await CloseAsync(host, voiceSessionId);
        await DrainAsync(host);

        failing.Calls.ShouldHaveSingleItem();
        healthy.Calls.ShouldHaveSingleItem().RecordSaved.ShouldBeTrue();
        store.Records.Single(static record => record.EndedAt is not null).EndReason.ShouldBe(VoiceSessionEndReason.Client);
    }

    [Fact]
    public async Task A_session_closed_with_DELETE_answers_before_a_hung_observer_returns()
    {
        var clock = new ManualClock();
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var hung = new RecordingVoiceSessionObserver("hung") { Hangs = true };

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [hung], clock);

        var voiceSessionId = await OpenAsync(host, provider, "session-delete-hung");

        try
        {
            // The close answers 204 with the closing record written, and the observer has not returned: an operator's DELETE
            // is not held by the code of a host's observer. The bound turns a DELETE that waits into a failure, not a hang.
            await CloseAsync(host, voiceSessionId).WaitAsync(LiveVoiceTests.Patience, TestContext.Current.CancellationToken);

            store.Records.Single(static record => record.EndedAt is not null).EndReason.ShouldBe(VoiceSessionEndReason.Client);

            await hung.EnteredAsync();
            hung.TokenCancelled.IsCompleted.ShouldBeFalse();

            // The budget is what ends it.
            await WaitUntil.TrueAsync(() => clock.Pending.Contains(VoiceSessionRecorder.ObserverBudget), "the observers' budget to be armed");
            clock.Advance(VoiceSessionRecorder.ObserverBudget);

            await hung.TokenCancelled.WaitAsync(LiveVoiceTests.Patience, TestContext.Current.CancellationToken);
            await DrainAsync(host);
        }
        finally
        {
            clock.Advance(VoiceSessionRecorder.ObserverBudget);
        }
    }

    [Fact]
    public async Task A_host_that_stops_writes_every_closing_record_and_waits_for_a_hung_observer_once_not_once_for_each_session()
    {
        var clock = new ManualClock();
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var hung = new RecordingVoiceSessionObserver("hung") { Hangs = true };

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [hung], clock);

        await OpenAsync(host, provider, "session-stop-a");
        await OpenAsync(host, provider, "session-stop-b");

        var shutdown = new LiveVoiceShutdownService(host.Services.GetRequiredService<LiveVoiceSessionRegistry>());
        var stopping = shutdown.StopAsync(TestContext.Current.CancellationToken);

        try
        {
            // Both closing records are written while the observer of the first session is still hung: the sessions are closed
            // one at a time, and a close that waited for its observers would hold the second session's record back for the
            // whole budget (and a third's for two).
            await WaitUntil.TrueAsync(
                () => store.Records.Count(static record => record.EndedAt is not null) == 2,
                "both closing records to be written",
                LiveVoiceTests.Patience);

            await WaitUntil.TrueAsync(() => hung.Calls.Count == 2, "the observer to be told of both sessions", LiveVoiceTests.Patience);

            // The stop waits for the observers, and for one budget: the two notices run together.
            stopping.IsCompleted.ShouldBeFalse();
            clock.Pending.Count(static due => due == VoiceSessionRecorder.ObserverBudget).ShouldBe(2);

            clock.Advance(VoiceSessionRecorder.ObserverBudget);

            await stopping.WaitAsync(LiveVoiceTests.Patience, TestContext.Current.CancellationToken);

            store.Records.Where(static record => record.EndedAt is not null)
                .ShouldAllBe(static record => record.EndReason == VoiceSessionEndReason.ServerShutdown);
        }
        finally
        {
            // Only a failing run needs this: a stop that waits for one session's observer before it closes the next arms a
            // budget for each, and every one of them is let run out so that the host can stop instead of hanging the run.
            await WaitUntil.TrueAsync(
                () =>
                {
                    clock.Advance(VoiceSessionRecorder.ObserverBudget);

                    return stopping.IsCompleted;
                },
                "the stop to finish once every budget ran out",
                LiveVoiceTests.Patience);
        }
    }

    [Fact]
    public async Task A_session_that_fails_to_open_is_announced_as_an_error_although_no_opening_record_was_written()
    {
        var store = new LoggingVoiceSessionStore(new VoiceServerEventLog());
        var observer = new RecordingVoiceSessionObserver("observer");

        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(provider, store, [observer]);

        // The provider refuses the create call: the session never opened, so its opening record was never written either.
        provider.CreateStatusCode = (int)HttpStatusCode.InternalServerError;

        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/voice/live/sessions",
            new LiveVoiceSessionCreateRequest { SessionId = "session-never-opened", Agent = Agent, Sdp = Sdp },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldNotBe(HttpStatusCode.OK);

        await observer.EnteredAsync();
        await DrainAsync(host);

        observer.Calls.ShouldHaveSingleItem().Record.EndReason.ShouldBe(VoiceSessionEndReason.Error);
        store.Records.ShouldAllBe(static record => record.EndedAt != null, "no opening record exists for a session that never opened");
    }

    private static Task<TraconTestHost> StartAsync(
        FakeGptLiveServer provider,
        LoggingVoiceSessionStore store,
        IReadOnlyList<IVoiceSessionObserver> observers,
        ManualClock? clock = null)
        => LiveVoiceTests.StartAsync(
            provider,
            configureServices: services =>
            {
                services.AddSingleton<IVoiceSessionStore>(store);

                foreach (var observer in observers)
                {
                    services.AddSingleton(observer);
                }

                if (clock is not null)
                {
                    // Only the observers' budget runs on the clock the test moves; the host's other timers keep real time.
                    services.AddSingleton(provider => new VoiceSessionRecorder(
                        provider.GetRequiredService<IVoiceSessionStore>(),
                        provider.GetServices<IVoiceSessionObserver>(),
                        provider.GetRequiredService<ILogger<VoiceSessionRecorder>>(),
                        clock));
                }
            });

    /// <summary>Waits for the notices the observers have not finished: they are started in the background.</summary>
    private static Task DrainAsync(TraconTestHost host)
        => host.Services.GetRequiredService<VoiceSessionRecorder>().DrainQueuedAsync()
            .WaitAsync(LiveVoiceTests.Patience, TestContext.Current.CancellationToken);

    private static async Task<Guid> OpenAsync(TraconTestHost host, FakeGptLiveServer provider, string sessionId)
    {
        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/voice/live/sessions",
            new LiveVoiceSessionCreateRequest { SessionId = sessionId, Agent = Agent, Sdp = Sdp },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await provider.WaitForAttachAsync(LiveVoiceTests.Patience);

        return (await TraconTestHost.ReadJsonAsync(response)).GetProperty("voiceSessionId").GetGuid();
    }

    private static async Task CloseAsync(TraconTestHost host, Guid voiceSessionId)
    {
        using var close = await host.Client.DeleteAsync(
            $"/tracon/api/voice/live/sessions/{voiceSessionId:D}",
            TestContext.Current.CancellationToken);

        close.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }
}
