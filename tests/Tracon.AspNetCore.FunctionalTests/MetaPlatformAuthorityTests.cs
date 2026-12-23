using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// <c>canAdministerPlatform</c> in the discovery answer is the gate of the installation-wide tenant routes: the Admin level
/// and platform authority.
/// </summary>
/// <remarks>
/// <para>
/// Every case asks both: the discovery answer and <c>GET /api/tenants</c> with the same credential. A field that disagrees
/// with the route would show a console screen that only answers <c>403</c>, or hide one the caller may use.
/// </para>
/// <para>
/// The identities are the three ways to hold platform authority (the static token, an API key with
/// <c>PlatformAdmin</c>, the <c>Tracon.PlatformAdmin</c> policy) and the anonymous local operator, in a single-tenant host
/// and in one that separates tenants.
/// </para>
/// </remarks>
public sealed class MetaPlatformAuthorityTests
{
    private const string Token = "platform-meta-token-4c1d";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_anonymous_local_operator_holds_platform_authority(bool tenants)
    {
        await using var host = await StartAsync(tenants);

        await ShouldAgreeAsync(host, expected: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_static_token_holds_platform_authority(bool tenants)
    {
        await using var host = await StartAsync(tenants, endpoints: static options => options.AuthToken = Token);

        await ShouldAgreeAsync(host, expected: true, bearer: Token);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "not-the-token")]
    [InlineData(true, "not-the-token")]
    public async Task A_caller_without_the_configured_token_holds_nothing(bool tenants, string? bearer)
    {
        await using var host = await StartAsync(tenants, endpoints: static options => options.AuthToken = Token);

        await ShouldAgreeAsync(host, expected: false, bearer: bearer, refusal: HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(false, ApiKeyScope.PlatformAdmin, true)]
    [InlineData(true, ApiKeyScope.PlatformAdmin, true)]
    [InlineData(false, ApiKeyScope.SecurityAdmin, false)]
    [InlineData(true, ApiKeyScope.SecurityAdmin, false)]
    public async Task An_api_key_holds_platform_authority_only_with_its_scope(bool tenants, ApiKeyScope scope, bool expected)
    {
        await using var host = await StartAsync(tenants);
        var key = await CreateKeyAsync(host, scope);

        await ShouldAgreeAsync(host, expected, bearer: key);
    }

    [Theory]
    [InlineData(ApiKeyScope.PlatformAdmin, true)]
    [InlineData(ApiKeyScope.SecurityAdmin, false)]
    public async Task An_api_key_beside_a_static_token_is_judged_by_its_scope(ApiKeyScope scope, bool expected)
    {
        await using var host = await StartAsync(tenants: true, endpoints: static options => options.AuthToken = Token);
        var key = await CreateKeyAsync(host, scope);

        await ShouldAgreeAsync(host, expected, bearer: key);
    }

    [Fact]
    public async Task A_claims_administrator_of_a_single_tenant_host_holds_platform_authority()
    {
        await using var host = await StartAsync(tenants: false, claims: true);

        await ShouldAgreeAsync(host, expected: true, claims: Caller.Admin);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_claims_administrator_of_a_multi_tenant_host_needs_the_platform_policy(bool platform, bool expected)
    {
        await using var host = await StartAsync(tenants: true, claims: true);

        await ShouldAgreeAsync(host, expected, claims: Caller.Admin with { Platform = platform });
    }

    [Fact]
    public async Task A_multi_tenant_host_without_the_platform_policy_gives_no_claims_caller_authority()
    {
        await using var host = await StartAsync(tenants: true, claims: true, platformPolicy: false);

        using var meta = Request("/tracon/api/meta", bearer: null, Caller.Admin, remote: null);
        using var answered = await host.Client.SendAsync(meta, TestContext.Current.CancellationToken);

        // Asking is not refusing: the console asks on every load, so the discovery answer leaves no refusal in the log.
        answered.StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Logs.AllText.ShouldNotContain("A cross-tenant request was refused");

        await ShouldAgreeAsync(host, expected: false, claims: Caller.Admin with { Platform = true });
        host.Logs.AllText.ShouldContain("A cross-tenant request was refused", customMessage: "the refused tenant route still logs");
    }

    [Fact]
    public async Task Platform_authority_without_the_admin_level_is_not_enough()
    {
        await using var host = await StartAsync(tenants: true, claims: true);

        await ShouldAgreeAsync(host, expected: false, claims: new Caller(Role: "operator", Platform: true));
    }

    [Theory]
    [InlineData("acme", true)]
    [InlineData("ACME", true)]
    [InlineData("globex", false)]
    [InlineData("not a tenant", false)]
    public async Task A_claims_administrator_whose_tenant_is_not_allowed_holds_nothing(string tenant, bool expected)
    {
        await using var host = await StartAsync(tenants: true, claims: true, allowedTenants: ["acme"]);

        await ShouldAgreeAsync(host, expected, claims: new Caller("admin", Platform: true, Tenant: tenant));
    }

    [Theory]
    [InlineData(ApiKeyScope.PlatformAdmin, true)]
    [InlineData(ApiKeyScope.SecurityAdmin, false)]
    public async Task A_key_presented_beside_a_host_policy_is_judged_by_its_scope(ApiKeyScope scope, bool expected)
    {
        // The access policy lets the principal in and the filter then judges the key: the key's scopes decide, whatever
        // platform authority the principal itself holds.
        await using var host = await StartAsync(
            tenants: true,
            claims: true,
            endpoints: static options => options.RequireAuthorization("Everyone"));
        var key = await CreateKeyAsync(host, scope);

        await ShouldAgreeAsync(host, expected, bearer: key, claims: Caller.Admin with { Platform = true });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unknown_or_revoked_key_beside_a_host_policy_leaves_the_caller_unknown(bool revoked)
    {
        // The policy admits the principal, but the data endpoints refuse the key: the discovery answer must not treat
        // the caller as known on the principal's strength.
        await using var host = await StartAsync(
            tenants: true,
            claims: true,
            endpoints: static options => options.RequireAuthorization("Everyone"));
        var key = revoked ? await CreateRevokedKeyAsync(host) : "ap_" + new string('x', 40);

        var meta = await ShouldAgreeAsync(
            host,
            expected: false,
            bearer: key,
            claims: Caller.Admin with { Platform = true },
            refusal: HttpStatusCode.Unauthorized);

        meta.GetProperty("version").ValueKind.ShouldBe(JsonValueKind.Null, meta.ToString());
    }

    [Fact]
    public async Task A_failing_platform_policy_costs_only_the_platform_field()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureTracon: static builder => builder.UseTenancy(static options => options.Enabled = true),
            configureServices: static services =>
            {
                AddClaims(services, platformPolicy: false);
                services.AddAuthorizationBuilder()
                    .AddPolicy(TraconPolicies.PlatformAdmin, static policy => policy.RequireAssertion(
                        static bool (_) => throw new InvalidOperationException("the permission store is down")));
            });
        using var request = Request("/tracon/api/meta", bearer: null, Caller.Admin, remote: null);

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var roles = document.RootElement.GetProperty("roles");
        roles.GetProperty("canAdministerPlatform").GetBoolean().ShouldBeFalse(body);
        roles.GetProperty("canAdminister").GetBoolean().ShouldBeTrue(body);
        roles.GetProperty("canRead").GetBoolean().ShouldBeTrue(body);
        host.Logs.AllText.ShouldContain("Platform authority could not be evaluated for the meta endpoint");
    }

    [Fact]
    public async Task A_remote_anonymous_caller_holds_nothing()
    {
        await using var host = await StartAsync(tenants: false, endpoints: static options => options.AllowRemoteAccess = true);

        await ShouldAgreeAsync(host, expected: false, remote: "203.0.113.10", refusal: HttpStatusCode.Unauthorized);
    }

    /// <returns>The discovery answer, for the assertions a case adds.</returns>
    private static async Task<JsonElement> ShouldAgreeAsync(
        TraconTestHost host,
        bool expected,
        string? bearer = null,
        Caller? claims = null,
        string? remote = null,
        HttpStatusCode refusal = HttpStatusCode.Forbidden)
    {
        using var meta = Request("/tracon/api/meta", bearer, claims, remote);
        using var metaResponse = await host.Client.SendAsync(meta, TestContext.Current.CancellationToken);
        var metaBody = await metaResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        metaResponse.StatusCode.ShouldBe(HttpStatusCode.OK, metaBody);

        using var document = JsonDocument.Parse(metaBody);
        document.RootElement.GetProperty("roles").GetProperty("canAdministerPlatform").GetBoolean().ShouldBe(expected, metaBody);

        using var tenants = Request("/tracon/api/tenants", bearer, claims, remote);
        using var tenantsResponse = await host.Client.SendAsync(tenants, TestContext.Current.CancellationToken);

        tenantsResponse.StatusCode.ShouldBe(
            expected ? HttpStatusCode.OK : refusal,
            await tenantsResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return document.RootElement.Clone();
    }

    private static HttpRequestMessage Request(string path, string? bearer, Caller? claims, string? remote)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (claims is not null)
        {
            request.Headers.Add(ClaimsHandler.RoleHeader, claims.Role);

            if (claims.Platform)
            {
                request.Headers.Add(ClaimsHandler.PlatformHeader, "yes");
            }

            if (claims.Tenant is not null)
            {
                request.Headers.Add(ClaimsHandler.TenantHeader, claims.Tenant);
            }
        }

        if (remote is not null)
        {
            request.Headers.Add(TraconTestHost.RemoteIpHeader, remote);
        }

        return request;
    }

    private static async Task<string> CreateKeyAsync(TraconTestHost host, ApiKeyScope scope)
    {
        var created = await host.Services.GetRequiredService<IApiKeyStore>().CreateAsync(
            new ApiKeyDraft { TenantId = "default", Name = "platform-probe", Scopes = [scope] },
            TestContext.Current.CancellationToken);

        return created.PlaintextKey;
    }

    private static async Task<string> CreateRevokedKeyAsync(TraconTestHost host)
    {
        var store = host.Services.GetRequiredService<IApiKeyStore>();
        var created = await store.CreateAsync(
            new ApiKeyDraft { TenantId = "default", Name = "revoked-probe", Scopes = [ApiKeyScope.PlatformAdmin] },
            TestContext.Current.CancellationToken);
        (await store.RevokeAsync("default", created.Record.Id, TestContext.Current.CancellationToken)).ShouldBeTrue();

        return created.PlaintextKey;
    }

    private static Task<TraconTestHost> StartAsync(
        bool tenants,
        bool claims = false,
        bool platformPolicy = true,
        Action<TraconEndpointOptions>? endpoints = null,
        string[]? allowedTenants = null)
        => TraconTestHost.StartAsync(
            configureTracon: tenants
                ? builder => builder.UseTenancy(options =>
                {
                    options.Enabled = true;
                    options.ClaimType = allowedTenants is null ? null : ClaimsHandler.TenantClaim;

                    foreach (var tenant in allowedTenants ?? [])
                    {
                        options.AllowedTenants.Add(tenant);
                    }
                })
                : null,
            configureEndpoints: endpoints,
            configureServices: claims ? services => AddClaims(services, platformPolicy) : null);

    private static void AddClaims(IServiceCollection services, bool platformPolicy)
    {
        services
            .AddAuthentication(ClaimsHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ClaimsHandler>(ClaimsHandler.SchemeName, configureOptions: null);

        var authorization = services.AddAuthorizationBuilder()
            .AddPolicy("Everyone", static policy => policy.RequireAuthenticatedUser())
            .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAuthenticatedUser())
            .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireAuthenticatedUser())
            .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireClaim(ClaimsHandler.RoleClaim, "admin"));

        if (platformPolicy)
        {
            authorization.AddPolicy(
                TraconPolicies.PlatformAdmin,
                static policy => policy.RequireClaim(ClaimsHandler.PlatformClaim, "yes"));
        }
    }

    private sealed record Caller(string Role, bool Platform, string? Tenant = null)
    {
        public static Caller Admin { get; } = new("admin", Platform: false);
    }

    /// <summary>
    /// Authenticates a request that carries the role header; the platform marker comes from a second header. A request
    /// without the role header stays anonymous, so the static token and API key cases are not turned into claims callers.
    /// </summary>
    private sealed class ClaimsHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "PlatformClaims";
        public const string RoleClaim = "tracon_role";
        public const string PlatformClaim = "tracon_platform";
        public const string RoleHeader = "X-Test-Claim-Role";
        public const string PlatformHeader = "X-Test-Claim-Platform";
        public const string TenantClaim = "tracon_tenant";
        public const string TenantHeader = "X-Test-Claim-Tenant";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[RoleHeader].ToString() is not { Length: > 0 } role)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new(ClaimTypes.Name, "operator"), new(RoleClaim, role) };

            if (Request.Headers[PlatformHeader].ToString() is { Length: > 0 } platform)
            {
                claims.Add(new Claim(PlatformClaim, platform));
            }

            if (Request.Headers[TenantHeader].ToString() is { Length: > 0 } tenant)
            {
                claims.Add(new Claim(TenantClaim, tenant));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
