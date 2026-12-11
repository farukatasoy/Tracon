using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The voice session store on a host with no voice layer: a host that runs its conversations on another platform writes
/// their records there, and the list endpoint shows them to the tenant that owns them.
/// </summary>
/// <remarks>
/// An in-memory host is the case that matters: a SQL provider has always registered its store, and an in-memory host had
/// none until a voice layer was turned on.
/// </remarks>
public sealed class VoiceSessionStoreWithoutVoiceTests
{
    private const string TenantHeader = "X-Tracon-Tenant";

    [Fact]
    public async Task A_record_the_host_writes_is_listed_for_its_tenant_and_for_no_other()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }));

        var store = host.Services.GetRequiredService<IVoiceSessionStore>();
        var id = Guid.NewGuid();

        await store.SaveAsync(
            new VoiceSessionRecord
            {
                Id = id,
                TenantId = "acme",
                SessionId = "external-1",
                AgentName = "external-tutor",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                EndedAt = DateTimeOffset.UtcNow,
                Turns = 9,
                EndReason = VoiceSessionEndReason.Agent,
                Provider = "elevenlabs-convai",
            },
            TestContext.Current.CancellationToken);

        var owner = await ListAsync(host, "acme");
        var record = owner.EnumerateArray().ShouldHaveSingleItem();

        record.GetProperty("id").GetGuid().ShouldBe(id);
        record.GetProperty("agentName").GetString().ShouldBe("external-tutor");
        record.GetProperty("provider").GetString().ShouldBe("elevenlabs-convai");
        record.GetProperty("turns").GetInt32().ShouldBe(9);

        (await ListAsync(host, "globex")).GetArrayLength().ShouldBe(0, "a record belongs to the tenant that wrote it");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_store_the_consumer_registers_wins_before_or_after_AddTracon(bool before)
    {
        var own = new OwnVoiceSessionStore();

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: before ? null : builder => builder.Services.AddSingleton<IVoiceSessionStore>(own),
            configureServices: before ? services => services.AddSingleton<IVoiceSessionStore>(own) : null);

        host.Services.GetRequiredService<IVoiceSessionStore>().ShouldBeSameAs(own);
    }

    private static async Task<JsonElement> ListAsync(TraconTestHost host, string tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/voice/sessions", UriKind.Relative));

        request.Headers.Add(TenantHeader, tenant);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private sealed class OwnVoiceSessionStore : IVoiceSessionStore
    {
        public ValueTask SaveAsync(VoiceSessionRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<VoiceSessionRecord>> QueryAsync(
            string tenantId,
            VoiceSessionQuery query,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<VoiceSessionRecord>>([]);
    }
}
