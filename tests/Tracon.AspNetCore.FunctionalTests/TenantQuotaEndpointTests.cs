using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>/api/tenants/{tenantId}/quotas</c>: the quota rules of the tenant the route names, managed by the operator of the
/// installation from outside the tenant.
/// </summary>
/// <remarks>
/// The callers here are the zero-configuration local operator (anonymous on loopback, which holds platform authority)
/// and API keys bound to one tenant. The claims caller in a read-only cross-tenant visit is in
/// <c>CrossTenantSwitchingTests</c>, with the rest of the target tenant header.
/// </remarks>
public sealed class TenantQuotaEndpointTests
{
    private const string TenantHeader = "X-Tracon-Tenant";

    private static Task<TraconTestHost> StartAsync()
        => TraconTestHost.StartAsync(static builder => builder.UseTenancy(static options =>
        {
            options.Enabled = true;
            options.AllowHeaderResolution = true;
        }));

    [Fact]
    public async Task An_operator_writes_another_tenants_rule_through_the_route_and_its_own_tenant_keeps_none()
    {
        await using var host = await StartAsync();

        using var saved = await host.Client.PutAsJsonAsync(
            new Uri("/tracon/api/tenants/Globex/quotas", UriKind.Relative),
            new { maxRuns = 5, period = "Daily" },
            TestContext.Current.CancellationToken);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var rule = (await saved.Content.ReadFromJsonAsync<QuotaDefinition>(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        rule.TenantId.ShouldBe("globex");
        rule.MaxRuns.ShouldBe(5);

        var listed = await host.Client.GetFromJsonAsync<List<QuotaDefinition>>(
            new Uri("/tracon/api/tenants/globex/quotas", UriKind.Relative),
            TestContext.Current.CancellationToken);
        listed.ShouldNotBeNull().ShouldHaveSingleItem().Id.ShouldBe(rule.Id);

        var own = await host.Client.GetFromJsonAsync<List<QuotaDefinition>>(
            new Uri("/tracon/api/quotas", UriKind.Relative),
            TestContext.Current.CancellationToken);
        own.ShouldNotBeNull().ShouldBeEmpty();

        var audit = await host.Services.GetRequiredService<IAuditLog>()
            .QueryAsync(new AuditQuery { TenantId = "globex", Action = "quota.create" }, TestContext.Current.CancellationToken);
        audit.ShouldHaveSingleItem().Entity.ShouldBe($"quota:{rule.Id}");
    }

    [Fact]
    public async Task Usage_answers_for_the_route_tenant_and_a_rule_of_another_tenant_is_not_found_on_delete()
    {
        await using var host = await StartAsync();
        var quotas = host.Services.GetRequiredService<IQuotaStore>();

        using var saved = await host.Client.PutAsJsonAsync(
            new Uri("/tracon/api/tenants/acme/quotas", UriKind.Relative),
            new { maxTokens = 1000 },
            TestContext.Current.CancellationToken);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var acmeRule = (await saved.Content.ReadFromJsonAsync<QuotaDefinition>(TestContext.Current.CancellationToken)).ShouldNotBeNull();

        using (var wrongTenant = await host.Client.DeleteAsync(
                   new Uri($"/tracon/api/tenants/globex/quotas/{acmeRule.Id}", UriKind.Relative),
                   TestContext.Current.CancellationToken))
        {
            wrongTenant.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        (await quotas.ListAsync("acme", TestContext.Current.CancellationToken)).ShouldHaveSingleItem();

        using (var usage = await host.Client.GetAsync(
                   new Uri("/tracon/api/tenants/acme/quotas/usage", UriKind.Relative),
                   TestContext.Current.CancellationToken))
        {
            usage.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await TraconTestHost.ReadJsonAsync(usage);
            body.GetProperty("tenantId").GetString().ShouldBe("acme");
            body.GetProperty("definitions").GetArrayLength().ShouldBe(1);
        }

        using (var deleted = await host.Client.DeleteAsync(
                   new Uri($"/tracon/api/tenants/acme/quotas/{acmeRule.Id}", UriKind.Relative),
                   TestContext.Current.CancellationToken))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await quotas.ListAsync("acme", TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_key_bound_to_one_tenant_reads_its_own_rules_through_the_route_and_not_another_tenants()
    {
        await using var host = await StartAsync();
        var key = await CreateKeyAsync(host, "acme", "PlatformRead");

        using (var own = WithKey(HttpMethod.Get, "/tracon/api/tenants/acme/quotas", key))
        using (var ownResponse = await host.Client.SendAsync(own, TestContext.Current.CancellationToken))
        {
            ownResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var other = WithKey(HttpMethod.Get, "/tracon/api/tenants/globex/quotas", key))
        using (var otherResponse = await host.Client.SendAsync(other, TestContext.Current.CancellationToken))
        {
            otherResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        using var write = WithKey(HttpMethod.Put, "/tracon/api/tenants/globex/quotas", key);
        write.Content = JsonContent.Create(new { maxRuns = 1 });
        using var writeResponse = await host.Client.SendAsync(write, TestContext.Current.CancellationToken);

        writeResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await host.Services.GetRequiredService<IQuotaStore>().ListAsync("globex", TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_malformed_route_tenant_answers_400()
    {
        await using var host = await StartAsync();

        using var response = await host.Client.PutAsJsonAsync(
            new Uri("/tracon/api/tenants/bad%20tenant/quotas", UriKind.Relative),
            new { maxRuns = 1 },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static async Task<string> CreateKeyAsync(TraconTestHost host, string tenant, params string[] scopes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tracon/api/api-keys")
        {
            Content = JsonContent.Create(new { name = $"{tenant}-key", scopes }),
        };
        request.Headers.Add(TenantHeader, tenant);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var created = await response.Content.ReadFromJsonAsync<ApiKeyCreationResult>(TestContext.Current.CancellationToken);

        return created.ShouldNotBeNull().PlaintextKey;
    }

    private static HttpRequestMessage WithKey(HttpMethod method, string path, string key)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        return request;
    }
}
