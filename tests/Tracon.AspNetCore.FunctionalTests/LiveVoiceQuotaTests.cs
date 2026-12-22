using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A run that a live voice session delegates is asked at the tenant's quota, as <c>POST /api/agents/{name}/run</c> is.
/// </summary>
/// <remarks>
/// The quota of a root run is asked in front of the recorder, by the surface that starts it. A delegation has no HTTP request
/// to be asked at, so a tenant whose quota was spent kept starting runs by talking.
/// </remarks>
public sealed class LiveVoiceQuotaTests
{
    private const string Agent = "code-agent";
    private const string Sdp = "v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\n";

    [Fact]
    public async Task A_delegation_of_a_tenant_whose_quota_is_spent_starts_no_run_and_the_caller_hears_so()
    {
        await using var provider = await FakeGptLiveServer.StartAsync();
        await using var host = await LiveVoiceTests.StartAsync(provider);

        // The limit is one run, and the run below spends it.
        await SaveQuotaAsync(host, maxRuns: 1);
        using (var spent = await RunAsync(host))
        {
            spent.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var refused = await RunAsync(host))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests, "the endpoint the guide compares the delegation with");
        }

        using var session = await host.Client.PostAsJsonAsync(
            "/tracon/api/voice/live/sessions",
            new LiveVoiceSessionCreateRequest { SessionId = "voice-quota", Agent = Agent, Sdp = Sdp },
            TestContext.Current.CancellationToken);
        session.StatusCode.ShouldBe(HttpStatusCode.OK);

        await provider.WaitForAttachAsync(LiveVoiceTests.Patience);
        await provider.SendInputTranscriptAsync(" Look up order 442", 3800, 4200);
        await provider.SendDelegationAsync("item_1", 3800);

        await WaitUntil.TrueAsync(
            () => provider.AppendsOf("session.thinking.append").Count > 0 || provider.AppendsOf("session.commentary.append").Count > 0,
            "the delegation to be answered",
            LiveVoiceTests.Patience);

        provider.AppendsOf("session.thinking.append").ShouldHaveSingleItem().ShouldContain("usage limit");
        provider.AppendsOf("session.commentary.append").ShouldBeEmpty();
        (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { Take = 10 }, TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem("only the run that spent the quota");
    }

    private static async Task SaveQuotaAsync(TraconTestHost host, long maxRuns)
        => await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
            Period = QuotaPeriod.Daily,
            MaxRuns = maxRuns,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

    private static async Task<HttpResponseMessage> RunAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/agents/{Agent}/run")
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
