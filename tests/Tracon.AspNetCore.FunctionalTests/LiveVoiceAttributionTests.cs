using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The runs a live voice session delegates are attributed to the user the host's identity pipeline named when the session
/// started, not to the audit actor.
/// </summary>
/// <remarks>
/// The pump runs after the request that started the session and opens the attribution scope itself. It used to open it
/// with the session record's creator, the audit actor read from a claim: a different value from the user a run, its quota
/// and its tool authorization belong to. With the scope now winning over the host's context on every read, that mix-up
/// would have reached every host; the user is read when the session starts and carried to the pump.
/// </remarks>
public sealed class LiveVoiceAttributionTests
{
    private const string Sdp = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n";

    [Fact]
    public async Task A_delegated_run_belongs_to_the_attributed_user_and_the_record_keeps_the_audit_actor()
    {
        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await LiveVoiceTests.StartAsync(
            provider,
            configureServices: static services =>
            {
                services.AddHttpContextAccessor();
                services.Replace(ServiceDescriptor.Singleton<IAuditActorResolver>(new FixedActor("actor-x")));
                services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(static provider =>
                    new RequestUser(provider.GetRequiredService<IHttpContextAccessor>())));
            });

        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/voice/live/sessions",
            new LiveVoiceSessionCreateRequest { SessionId = "voice-attribution", Agent = "code-agent", Sdp = Sdp },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await provider.WaitForAttachAsync(LiveVoiceTests.Patience);
        await provider.SendInputTranscriptAsync(" Look up order 442", 3800, 4200);
        await provider.SendDelegationAsync("item_1", 3800);

        var runs = host.Services.GetRequiredService<IRunStore>();

        var run = await WaitUntil.ValueAsync(
            async () => (await runs.QueryRunsAsync(new RunQuery { Take = 10 }, TestContext.Current.CancellationToken))
                .FirstOrDefault(static record => record.Status is RunStatus.Completed or RunStatus.Failed),
            static record => record is not null,
            "the delegated run to finish",
            LiveVoiceTests.Patience);

        run!.UserId.ShouldBe("user-y", "the user of the identity pipeline, not the audit actor");
        run.Labels.ShouldNotBeNull()["tracon.voice"].ShouldBe("live-delegation");
    }

    [Fact]
    public async Task A_context_that_throws_at_start_opens_the_session_and_logs_that_its_runs_have_no_user()
    {
        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await LiveVoiceTests.StartAsync(
            provider,
            configureServices: static services =>
                services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(new ThrowingContext())));

        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/voice/live/sessions",
            new LiveVoiceSessionCreateRequest { SessionId = "voice-attribution-fault", Agent = "code-agent", Sdp = Sdp },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Logs.AllText.ShouldContain("The voice session's delegated runs run with no user.");
    }

    private sealed class ThrowingContext : IRunAttributionContext
    {
        public string? UserId => throw new InvalidOperationException("The identity pipeline is down.");

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>Answers "user-y" inside a request and a service identity outside one; never the ambient scope.</summary>
    private sealed class RequestUser(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext is null ? "svc" : "user-y";

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    private sealed class FixedActor(string actor) : IAuditActorResolver
    {
        public string? Resolve() => actor;
    }
}
