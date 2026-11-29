using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What an <see cref="IVoiceSessionObserver"/> is told when a provider-hosted live session ends: only the closing record
/// announces anything, once, and nothing an observer does changes how the session closes.
/// </summary>
/// <remarks>
/// A live session writes its record twice: when the provider session opens (no end yet) and when it closes. The first is not
/// an end, so it must not reach an observer; a test that only looked at the close could not tell the two apart.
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

        // The close returns after the observers were told.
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

        failing.Calls.ShouldHaveSingleItem();
        healthy.Calls.ShouldHaveSingleItem().RecordSaved.ShouldBeTrue();
        store.Records.Single(static record => record.EndedAt is not null).EndReason.ShouldBe(VoiceSessionEndReason.Client);
    }

    private static Task<TraconTestHost> StartAsync(
        FakeGptLiveServer provider,
        LoggingVoiceSessionStore store,
        IReadOnlyList<IVoiceSessionObserver> observers)
        => LiveVoiceTests.StartAsync(
            provider,
            configureServices: services =>
            {
                services.AddSingleton<IVoiceSessionStore>(store);

                foreach (var observer in observers)
                {
                    services.AddSingleton(observer);
                }
            });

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
