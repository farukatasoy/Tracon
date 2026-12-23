using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The discovery endpoint answers every caller, but tells the build version and the store implementations only to a
/// caller the other endpoints would admit.
/// </summary>
/// <remarks>
/// The claim under test is a boundary: the same request with and without a credential, from this machine and from the
/// network, through a reverse proxy, with the policy, the static token and an API key each on its own and together. A
/// narrow answer is still <c>200</c>; the interface must be able to read the authentication method before sign-in.
/// </remarks>
public sealed class MetaEndpointHardeningTests
{
    private const string Meta = "/tracon/api/meta";
    private const string RemoteAddress = "203.0.113.10";
    private const string Token = "meta-test-token-7f3a";

    [Fact]
    public async Task The_anonymous_local_operator_reads_the_full_answer()
    {
        await using var host = await TraconTestHost.StartAsync();

        var json = await GetAsync(host);

        ShouldBeFull(json);
    }

    [Fact]
    public async Task An_anonymous_remote_caller_reads_no_version_and_no_storage()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
            });

        var json = await GetAsync(host, remote: RemoteAddress);

        ShouldBeNarrow(json);
        json.GetProperty("authentication").GetProperty("requiresBearerToken").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_remote_caller_is_narrowed_while_remote_access_is_off()
    {
        await using var host = await TraconTestHost.StartAsync();

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress));
    }

    [Theory]
    [InlineData("X-Forwarded-For", RemoteAddress)]
    [InlineData("Forwarded", "for=203.0.113.10;proto=https")]
    [InlineData("X-Real-IP", RemoteAddress)]
    public async Task A_loopback_connection_that_a_proxy_forwarded_is_narrowed(string header, string value)
    {
        await using var host = await TraconTestHost.StartAsync();

        using var request = Request();
        request.Headers.TryAddWithoutValidation(header, value);

        ShouldBeNarrow(await SendAsync(host, request));
    }

    [Fact]
    public async Task An_anonymous_remote_caller_is_narrowed_when_remote_access_has_no_authentication_method()
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress));
    }

    [Fact]
    public async Task An_anonymous_local_page_of_another_site_is_narrowed()
    {
        await using var host = await TraconTestHost.StartAsync();

        using var request = Request();
        request.Headers.TryAddWithoutValidation("Origin", "https://attacker.example");

        ShouldBeNarrow(await SendAsync(host, request));
    }

    [Fact]
    public async Task The_static_token_opens_the_full_answer_and_a_wrong_one_does_not()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
            });

        ShouldBeFull(await GetAsync(host, remote: RemoteAddress, bearer: Token));
        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress, bearer: Token + "-wrong"));
    }

    [Fact]
    public async Task A_valid_api_key_opens_the_full_answer_next_to_the_static_token()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
            });

        var key = await CreateKeyAsync(host, "default");

        ShouldBeFull(await GetAsync(host, remote: RemoteAddress, bearer: key.PlaintextKey));
    }

    [Fact]
    public async Task A_valid_api_key_opens_the_full_answer_when_keys_are_the_only_method()
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        var key = await CreateKeyAsync(host, "default");

        ShouldBeFull(await GetAsync(host, remote: RemoteAddress, bearer: key.PlaintextKey));
    }

    [Fact]
    public async Task A_revoked_key_reads_the_narrow_answer()
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        var key = await CreateKeyAsync(host, "default");
        (await host.Services.GetRequiredService<IApiKeyStore>()
            .RevokeAsync(key.Record.TenantId, key.Record.Id, TestContext.Current.CancellationToken)).ShouldBeTrue();

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress, bearer: key.PlaintextKey));
    }

    [Fact]
    public async Task A_key_of_a_tenant_off_the_allow_list_or_against_the_tenant_header_reads_the_narrow_answer()
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
                options.AllowedTenants.Add("tenant-a");
            }),
            configureEndpoints: static options => options.AllowRemoteAccess = true);

        var outside = await CreateKeyAsync(host, "tenant-b");
        var inside = await CreateKeyAsync(host, "tenant-a");

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress, bearer: outside.PlaintextKey));
        ShouldBeFull(await GetAsync(host, remote: RemoteAddress, bearer: inside.PlaintextKey));

        // A key bound to one tenant that names another in the header is refused by every data endpoint.
        using var conflicting = Request(remote: RemoteAddress, bearer: inside.PlaintextKey);
        conflicting.Headers.TryAddWithoutValidation("X-Tracon-Tenant", "tenant-c");

        ShouldBeNarrow(await SendAsync(host, conflicting));
    }

    [Fact]
    public async Task A_bearer_value_never_bypasses_the_authorization_policy()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
                options.RequireAuthorization("Operators");
            },
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy("Operators", static policy => policy.RequireClaim(ClaimTypes.Role, "operator")));

        // The caller is authenticated (the test scheme admits everyone) but holds no role the policy asks for.
        var json = await GetAsync(host, remote: RemoteAddress, bearer: Token);

        ShouldBeNarrow(json);
    }

    [Fact]
    public async Task A_caller_the_policy_admits_reads_the_full_answer_only_with_the_token_as_well()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
                options.RequireAuthorization("Everyone");
            },
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy("Everyone", static policy => policy.RequireAuthenticatedUser()));

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress));
        ShouldBeFull(await GetAsync(host, remote: RemoteAddress, bearer: Token));
    }

    [Fact]
    public async Task A_caller_the_policy_admits_reads_the_full_answer_when_the_policy_is_the_only_method()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.RequireAuthorization("Everyone");
            },
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy("Everyone", static policy => policy.RequireAuthenticatedUser()));

        ShouldBeFull(await GetAsync(host, remote: RemoteAddress));
    }

    [Fact]
    public async Task The_endpoint_is_not_there_when_the_option_is_off()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.MapMetaEndpoint = false,
            withOpenApi: true);

        using var response = await host.Client.GetAsync(new Uri(Meta, UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty("the router answered, not the endpoint");

        using var document = await host.Client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);
        var paths = (await TraconTestHost.ReadJsonAsync(document)).GetProperty("paths");

        paths.TryGetProperty("/tracon/api/meta", out _).ShouldBeFalse();
        paths.TryGetProperty("/tracon/api/agents", out _).ShouldBeTrue("only the discovery endpoint is left out");
    }

    [Fact]
    public async Task A_failing_key_store_narrows_the_answer_instead_of_failing_it()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.AllowRemoteAccess = true,
            configureServices: static services => services.Replace(ServiceDescriptor.Singleton<IApiKeyStore, ThrowingApiKeyStore>()));

        var json = await GetAsync(host, remote: RemoteAddress, bearer: "ap_" + new string('x', 40));

        ShouldBeNarrow(json);
        host.Logs.AllText.ShouldContain("The caller of the meta endpoint could not be identified");
    }

    [Fact]
    public async Task A_failing_authorization_service_narrows_the_answer_and_grants_no_role()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.RequireAuthorization("Everyone"),
            configureServices: static services =>
            {
                TestAuthenticationHandler.Add(services)
                    .AddAuthorizationBuilder()
                    .AddPolicy("Everyone", static policy => policy.RequireAuthenticatedUser())
                    .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAuthenticatedUser())
                    .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireAuthenticatedUser())
                    .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAuthenticatedUser());

                services.Replace(ServiceDescriptor.Singleton<IAuthorizationService, ThrowingAuthorizationService>());
            });

        var json = await GetAsync(host);

        ShouldBeNarrow(json);
        host.Logs.AllText.ShouldContain("The caller of the meta endpoint could not be identified");

        // The role policies are registered, so the failing service is asked for each one and grants none.
        var roles = json.GetProperty("roles");
        roles.GetProperty("canRead").GetBoolean().ShouldBeFalse();
        roles.GetProperty("canOperate").GetBoolean().ShouldBeFalse();
        roles.GetProperty("canAdminister").GetBoolean().ShouldBeFalse();
        host.Logs.AllText.ShouldContain("no role is reported");
    }

    [Fact]
    public async Task A_caller_the_host_identified_reads_the_narrow_answer_where_the_data_endpoints_refuse_it()
    {
        // The host's authentication identified the caller from a header of its own scheme, but with no token, no policy
        // and no role policies the data endpoints still refuse a remote caller as anonymous.
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.AllowRemoteAccess = true,
            configureServices: static services => TestAuthenticationHandler.Add(services));

        using var agents = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/agents", UriKind.Relative));
        agents.Headers.Add(TraconTestHost.RemoteIpHeader, RemoteAddress);
        agents.Headers.TryAddWithoutValidation("Authorization", "Basic dXNlcjpwYXNz");
        using var refused = await host.Client.SendAsync(agents, TestContext.Current.CancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var meta = Request(remote: RemoteAddress);
        meta.Headers.TryAddWithoutValidation("Authorization", "Basic dXNlcjpwYXNz");

        ShouldBeNarrow(await SendAsync(host, meta));
    }

    [Fact]
    public async Task A_policy_bound_to_its_own_scheme_is_judged_with_that_scheme()
    {
        // No default scheme: only the policy names the scheme, as the authorization middleware reads it on a data endpoint.
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.RequireAuthorization("SchemeBound");
            },
            configureServices: static services =>
            {
                services.AddAuthentication()
                    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthenticationHandler>(
                        TestAuthenticationHandler.SchemeName,
                        configureOptions: null);
                services.AddAuthorizationBuilder().AddPolicy("SchemeBound", static policy => policy
                    .AddAuthenticationSchemes(TestAuthenticationHandler.SchemeName)
                    .RequireAuthenticatedUser());
            });

        ShouldBeFull(await GetAsync(host, remote: RemoteAddress));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public async Task A_blank_or_foreign_authorization_header_reads_the_narrow_answer(string header)
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        using var request = Request(remote: RemoteAddress);
        request.Headers.TryAddWithoutValidation("Authorization", header);

        ShouldBeNarrow(await SendAsync(host, request));
    }

    [Fact]
    public async Task An_oversized_authorization_header_reads_the_narrow_answer()
    {
        await using var host = await TraconTestHost.StartAsync(configureEndpoints: static options => options.AllowRemoteAccess = true);

        ShouldBeNarrow(await GetAsync(host, remote: RemoteAddress, bearer: "ap_" + new string('a', 16 * 1024)));
    }

    [Fact]
    public async Task Concurrent_known_and_unknown_callers_each_read_their_own_answer()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options =>
            {
                options.AllowRemoteAccess = true;
                options.AuthToken = Token;
            });

        var calls = Enumerable.Range(0, 40)
            .Select(index => (Known: index % 2 == 0, Answer: GetAsync(host, remote: RemoteAddress, bearer: index % 2 == 0 ? Token : null)))
            .ToList();

        await Task.WhenAll(calls.Select(static call => call.Answer));

        foreach (var (known, answer) in calls)
        {
            if (known)
            {
                ShouldBeFull(await answer);
            }
            else
            {
                ShouldBeNarrow(await answer);
            }
        }
    }

    [Fact]
    public async Task An_aborted_request_is_not_swallowed_as_an_unknown_caller()
    {
        // Called directly: a client that goes away cannot read an answer, so only the judgement itself shows whether the
        // abort surfaced or was taken for a failing store.
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IApiKeyStore, CancelledApiKeyStore>()
            .BuildServiceProvider();

        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        var httpContext = new DefaultHttpContext { RequestServices = services, RequestAborted = aborted.Token };
        httpContext.Request.Headers.Authorization = "Bearer ap_" + new string('x', 40);

        var options = new TraconEndpointOptions { AllowRemoteAccess = true };
        var identity = new MetaCallerIdentity(options, TraconRolePolicies.Resolve(services, options));

        await Should.ThrowAsync<OperationCanceledException>(async () => await identity.IdentifyAsync(httpContext));
    }

    private static void ShouldBeFull(JsonElement json)
    {
        json.GetProperty("version").GetString().ShouldNotBeNullOrWhiteSpace(json.ToString());
        json.GetProperty("storage").GetProperty("runStore").GetString().ShouldNotBeNullOrWhiteSpace(json.ToString());
        json.GetProperty("protocol").GetProperty("targetTenantHeader").GetString().ShouldBe("X-Tracon-Target-Tenant", json.ToString());
    }

    private static void ShouldBeNarrow(JsonElement json)
    {
        json.GetProperty("version").ValueKind.ShouldBe(JsonValueKind.Null, json.ToString());
        json.GetProperty("storage").ValueKind.ShouldBe(JsonValueKind.Null, json.ToString());
        json.GetProperty("protocol").ValueKind.ShouldBe(JsonValueKind.Null, json.ToString());

        // What the interface needs before sign-in stays.
        json.GetProperty("prefix").GetString().ShouldBe("/tracon");
        json.GetProperty("authentication").ValueKind.ShouldBe(JsonValueKind.Object);
        json.GetProperty("roles").ValueKind.ShouldBe(JsonValueKind.Object);
    }

    private static HttpRequestMessage Request(string? remote = null, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Meta, UriKind.Relative));

        if (remote is not null)
        {
            request.Headers.Add(TraconTestHost.RemoteIpHeader, remote);
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return request;
    }

    private static async Task<JsonElement> GetAsync(TraconTestHost host, string? remote = null, string? bearer = null)
    {
        using var request = Request(remote, bearer);

        return await SendAsync(host, request);
    }

    private static async Task<JsonElement> SendAsync(TraconTestHost host, HttpRequestMessage request)
    {
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static async Task<ApiKeyCreationResult> CreateKeyAsync(TraconTestHost host, string tenantId)
        => await host.Services.GetRequiredService<IApiKeyStore>().CreateAsync(
            new ApiKeyDraft { TenantId = tenantId, Name = "meta-probe", Scopes = [ApiKeyScope.AgentsRead] },
            TestContext.Current.CancellationToken);

    /// <summary>A key store whose lookup fails, as a store whose database is down does.</summary>
    private sealed class ThrowingApiKeyStore : IApiKeyStore
    {
        public ValueTask<ApiKeyCreationResult> CreateAsync(ApiKeyDraft draft, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The key store is down.");

        public ValueTask<IReadOnlyList<ApiKeyRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The key store is down.");

        public ValueTask<ApiKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> keyHash, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The key store is down.");

        public ValueTask<bool> RevokeAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The key store is down.");

        public ValueTask TouchLastUsedAsync(Guid id, DateTimeOffset usedAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The key store is down.");

        public ValueTask<bool> HasActiveScopeAsync(ApiKeyScope scope, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    /// <summary>A key store whose lookup observes the request's cancellation.</summary>
    private sealed class CancelledApiKeyStore : IApiKeyStore
    {
        public ValueTask<ApiKeyCreationResult> CreateAsync(ApiKeyDraft draft, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<ApiKeyRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<ApiKeyRecord?> FindByHashAsync(ReadOnlyMemory<byte> keyHash, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return ValueTask.FromResult<ApiKeyRecord?>(null);
        }

        public ValueTask<bool> RevokeAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask TouchLastUsedAsync(Guid id, DateTimeOffset usedAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> HasActiveScopeAsync(ApiKeyScope scope, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);
    }

    /// <summary>An authorization service that fails, as one backed by an unreachable permission store does.</summary>
    private sealed class ThrowingAuthorizationService : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements)
            => throw new InvalidOperationException("The permission store is down.");

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
            => throw new InvalidOperationException("The permission store is down.");
    }
}
