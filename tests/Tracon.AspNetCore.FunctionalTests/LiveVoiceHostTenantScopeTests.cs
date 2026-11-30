using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A live voice delegation runs its agent inside the application's own tenant scope, opened for the tenant that created the
/// session, long after that request ended.
/// </summary>
/// <remarks>
/// The session's pump outlives the request that created it and turns each delegation into a run. Tracon opened its own
/// ambient tenant on the pump, but not the application's: an application that keeps the request's tenant on the request had
/// its tools read no tenant in a delegated run.
/// </remarks>
public sealed class LiveVoiceHostTenantScopeTests
{
    private const string Agent = "voice-tenant-agent";
    private const string TenantHeader = "X-Tracon-Tenant";
    private const string Sdp = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n";

    [Fact]
    public async Task A_delegated_run_reads_the_host_tenant_of_the_tenant_that_created_the_session()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader);
        var model = new HostTenantReadingModelProvider(probe);

        await using var live = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(live, probe, model);

        await CreateAndDelegateAsync(host, live, "acme");

        // The read is held until the request that created the session is gone from the delegation's own flow.
        await WaitUntil.TrueAsync(() => model.Calls == 1, "the delegation to reach the model", LiveVoiceTests.Patience);
        await model.RequestsGoneAsync();
        model.Open();

        await WaitUntil.TrueAsync(() => !model.Reads.IsEmpty, "the delegated run to read its tenant", LiveVoiceTests.Patience);
        model.Reads.Values.ShouldHaveSingleItem().ShouldBe("acme");
        await WaitUntil.TrueAsync(() => probe.Begins == 1 && probe.Disposes == 1, "the delegation to close the scope it opened", LiveVoiceTests.Patience);
    }

    [Fact]
    public async Task A_host_scope_that_cannot_open_fails_the_delegation_without_a_run()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader) { ThrowOnBegin = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();

        await using var live = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(live, probe, model);

        await CreateAndDelegateAsync(host, live, "acme");

        await WaitUntil.TrueAsync(
            () => host.Logs.Entries.Any(static entry => entry.Contains("delegation item_1", StringComparison.Ordinal)
                && entry.Contains("private-host-detail", StringComparison.Ordinal)),
            "the delegation to be logged as failed",
            LiveVoiceTests.Patience);

        model.Calls.ShouldBe(0, "no delegated run starts outside the application's tenant");
    }

    [Fact]
    public async Task A_host_scope_that_cannot_close_is_logged_and_the_delegation_still_answers()
    {
        var probe = new HostTenantProbe(HostTenantShape.RequestBound, TenantHeader) { ThrowOnDispose = true };
        var model = new HostTenantReadingModelProvider(probe);
        model.Open();

        await using var live = await FakeGptLiveServer.StartAsync();
        await using var host = await StartAsync(live, probe, model);

        await CreateAndDelegateAsync(host, live, "acme");

        await WaitUntil.TrueAsync(
            () => string.Join(' ', live.AppendsOf("session.commentary.append")).Contains("read:", StringComparison.Ordinal),
            "the delegation to speak its answer",
            LiveVoiceTests.Patience);
        await WaitUntil.TrueAsync(
            () => host.Logs.Entries.Any(static entry => entry.StartsWith("Error", StringComparison.Ordinal)
                && entry.Contains("could not be closed after delegation", StringComparison.Ordinal)),
            "the failed close to be logged",
            LiveVoiceTests.Patience);
    }

    private static async Task CreateAndDelegateAsync(TraconTestHost host, FakeGptLiveServer live, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/voice/live/sessions", UriKind.Relative))
        {
            Content = JsonContent.Create(new LiveVoiceSessionCreateRequest { SessionId = "session-1", Agent = Agent, Sdp = Sdp }),
        };
        request.Headers.Add(TenantHeader, tenant);

        using (var created = await host.Client.SendAsync(request, TestContext.Current.CancellationToken))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK, await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        await live.WaitForAttachAsync(LiveVoiceTests.Patience);
        await live.SendInputTranscriptAsync(" Which tenant am I", 3800, 4200);
        await live.SendDelegationAsync("item_1", 3800);
    }

    private static Task<TraconTestHost> StartAsync(FakeGptLiveServer live, HostTenantProbe probe, HostTenantReadingModelProvider model)
        => TraconTestHost.StartAsync(
            configureTracon: builder =>
            {
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });

                builder
                    .AddModelProvider(model)
                    .AddAgent(TestData.Definition(Agent) with
                    {
                        Model = new ModelBinding { Provider = HostTenantReadingModelProvider.ProviderName, Model = HostTenantReadingModelProvider.ModelName },
                    })
                    .UseOpenAI(options =>
                    {
                        options.ApiKey = "test-openai-key";
                        options.Endpoint = live.BaseAddress;
                    })
                    .UseOpenAILive(options => options.Endpoint = live.BaseAddress)
                    .UseLiveVoice();
            },
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);
                services.AddHttpContextAccessor();
                services.AddSingleton<IHostTenantScope>(probe);
            },
            configureApp: probe.Watch);
}
