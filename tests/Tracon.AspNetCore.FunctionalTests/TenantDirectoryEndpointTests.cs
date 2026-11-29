using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>GET /api/tenants/directory</c> lists the tenants a platform operator can target: the built-in directory joins the
/// registered tenants with the retention source, a host's own directory wins, the allow list narrows the list, and the
/// list is not handed out while cross-tenant access is off.
/// </summary>
/// <remarks>
/// The caller is the anonymous local operator of a header-tenancy host, which has platform authority; the refusal of a
/// caller without it is the same filter <c>GET /api/tenants</c> has, and is asked here with a tenant-bound API key.
/// </remarks>
public sealed class TenantDirectoryEndpointTests
{
    private const string Path = "/tracon/api/tenants/directory";

    private static Task<TraconTestHost> StartAsync(
        CrossTenantAccessMode mode,
        Action<IServiceCollection>? services = null,
        Action<TraconTenancyOptions>? tenancy = null)
        => TraconTestHost.StartAsync(
            builder => builder.UseTenancy(options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
                tenancy?.Invoke(options);
            }),
            options => options.CrossTenantAccess = mode,
            services);

    private static async Task<List<TenantDirectoryEntry>> ListAsync(TraconTestHost host)
    {
        using var response = await host.Client.GetAsync(new Uri(Path, UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return (await response.Content.ReadFromJsonAsync<List<TenantDirectoryEntry>>(TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task The_built_in_directory_joins_the_registered_tenants_with_the_retention_source()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);

        await host.Services.GetRequiredService<ITenantStore>().SaveAsync(
            new TenantDescriptor { Id = Guid.Empty, Slug = "globex", DisplayName = "Globex Corp" });
        await host.Services.GetRequiredService<IRetentionPolicyStore>().SavePolicyAsync(
            new RetentionPolicy
            {
                Id = Guid.NewGuid(),
                TenantId = "acme",
                Target = "run_events",
                MaxAgeDays = 30,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        var listed = await ListAsync(host);

        listed.Select(static entry => entry.TenantId).ShouldBe(["acme", "default", "globex"]);
        listed.Single(static entry => string.Equals(entry.TenantId, "globex", StringComparison.Ordinal)).DisplayName.ShouldBe("Globex Corp");
        listed.Single(static entry => string.Equals(entry.TenantId, "acme", StringComparison.Ordinal)).DisplayName.ShouldBeNull();
    }

    [Fact]
    public async Task A_hosts_own_directory_wins_and_its_answer_is_made_canonical()
    {
        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadOnly,
            static services => services.AddSingleton<ITenantDirectory>(new FixedDirectory(
                new TenantDirectoryEntry { TenantId = "Zeta" },
                new TenantDirectoryEntry { TenantId = "zeta", DisplayName = "Zeta Ltd" },
                new TenantDirectoryEntry { TenantId = "../escape", DisplayName = "dropped" },
                new TenantDirectoryEntry { TenantId = "alpha", DisplayName = " " })));

        var listed = await ListAsync(host);

        listed.Select(static entry => entry.TenantId).ShouldBe(["alpha", "zeta"]);
        listed[0].DisplayName.ShouldBeNull();
        listed[1].DisplayName.ShouldBe("Zeta Ltd");
        host.Logs.Entries.ShouldNotContain(static entry => entry.Contains("../escape", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_allow_list_narrows_the_list()
    {
        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadOnly,
            static services => services.AddSingleton<ITenantDirectory>(new FixedDirectory(
                new TenantDirectoryEntry { TenantId = "acme" },
                new TenantDirectoryEntry { TenantId = "globex" })),
            static tenancy =>
            {
                tenancy.AllowedTenants.Add("default");
                tenancy.AllowedTenants.Add("ACME");
            });

        (await ListAsync(host)).Select(static entry => entry.TenantId).ShouldBe(["acme"]);
    }

    [Fact]
    public async Task While_off_the_list_is_not_handed_out()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.Off);

        using var response = await host.Client.GetAsync(new Uri(Path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_single_tenant_installation_does_not_hand_out_the_list()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadWrite);

        using var response = await host.Client.GetAsync(new Uri(Path, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_tenant_bound_key_without_the_platform_scope_is_refused()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);

        using var create = new HttpRequestMessage(HttpMethod.Post, new Uri("/tracon/api/api-keys", UriKind.Relative))
        {
            Content = JsonContent.Create(new { name = "reader", scopes = new[] { "RunsRead", "PlatformRead" } }),
        };
        create.Headers.Add("X-Tracon-Tenant", "acme");
        using var created = await host.Client.SendAsync(create, TestContext.Current.CancellationToken);
        var key = (await created.Content.ReadFromJsonAsync<ApiKeyCreationResult>()).ShouldNotBeNull().PlaintextKey;

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Path, UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_failing_directory_answers_500_without_its_message()
    {
        const string Leak = "directory host db.internal refused login for svc-tenants";

        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadOnly,
            static services => services.AddSingleton<ITenantDirectory>(new ThrowingDirectory(Leak)));

        using var response = await host.Client.GetAsync(new Uri(Path, UriKind.Relative), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe("Tenant directory unavailable");
        body.ShouldNotContain("svc-tenants");
        body.ShouldNotContain("db.internal");
    }

    [Fact]
    public async Task A_cancelled_request_cancels_the_directory_call()
    {
        var directory = new BlockingDirectory();

        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadOnly,
            services => services.AddSingleton<ITenantDirectory>(directory));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var call = host.Client.GetAsync(new Uri(Path, UriKind.Relative), cancellation.Token);

        await directory.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(call);
        (await directory.Observed.Task.WaitAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    private sealed class FixedDirectory(params TenantDirectoryEntry[] entries) : ITenantDirectory
    {
        public ValueTask<IReadOnlyList<TenantDirectoryEntry>> ListAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<TenantDirectoryEntry>>(entries);
    }

    private sealed class ThrowingDirectory(string message) : ITenantDirectory
    {
        public ValueTask<IReadOnlyList<TenantDirectoryEntry>> ListAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(message);
    }

    private sealed class BlockingDirectory : ITenantDirectory
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<IReadOnlyList<TenantDirectoryEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
            }
            catch (OperationCanceledException)
            {
                Observed.TrySetResult(true);
                throw;
            }

            return [];
        }
    }
}
