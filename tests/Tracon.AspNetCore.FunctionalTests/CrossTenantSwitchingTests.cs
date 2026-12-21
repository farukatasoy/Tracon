using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A platform operator points the management API at another tenant with the target tenant header: off by default,
/// read-only or read-write when the installation opts in, refused on every surface that is not the management API,
/// and refused to anybody without platform authority.
/// </summary>
/// <remarks>
/// <para>
/// The callers are claims principals whose tenant comes from a claim, the composition a multi-tenant SaaS host has:
/// there the caller cannot reach another tenant by sending a header, and the target tenant header is the only way across.
/// Two tenants each run one agent, with a message that names the tenant, so a list that answers from the wrong tenant
/// shows the wrong message.
/// </para>
/// <para>
/// The event stream is the case an endpoint filter alone cannot serve: it is written after the filter returned. A run
/// read through the target tenant but streamed from the caller's own would answer an empty stream.
/// </para>
/// </remarks>
public sealed class CrossTenantSwitchingTests
{
    private const string Header = TraconEndpointOptions.TargetTenantHeaderName;
    private const string Agent = "kod-agent";

    private static Task<TraconTestHost> StartAsync(
        CrossTenantAccessMode mode,
        bool registerPlatformPolicy = true,
        bool registerRolePolicies = false,
        Action<TraconTenancyOptions>? tenancy = null,
        Action<ITraconBuilder>? tracon = null,
        Action<IServiceCollection>? services = null,
        Action<Microsoft.AspNetCore.Builder.WebApplication>? afterMap = null)
        => TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddAgent(TestData.Definition(Agent));
                builder.UseTenancy(options =>
                {
                    options.Enabled = true;
                    options.ClaimType = HeaderClaimsHandler.TenantClaim;
                    tenancy?.Invoke(options);
                });
                tracon?.Invoke(builder);
            },
            options => options.CrossTenantAccess = mode,
            collection =>
            {
                AddClaimsAuthentication(collection, registerPlatformPolicy, registerRolePolicies);
                services?.Invoke(collection);
            },
            configureAfterMap: afterMap);

    private static void AddClaimsAuthentication(IServiceCollection services, bool registerPlatformPolicy, bool registerRolePolicies)
    {
        services
            .AddAuthentication(HeaderClaimsHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, HeaderClaimsHandler>(HeaderClaimsHandler.SchemeName, configureOptions: null);

        var authorization = services.AddAuthorizationBuilder();

        if (registerPlatformPolicy)
        {
            authorization.AddPolicy(
                TraconPolicies.PlatformAdmin,
                static policy => policy.RequireClaim(HeaderClaimsHandler.PlatformClaim, "yes"));
        }

        if (registerRolePolicies)
        {
            authorization.AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAuthenticatedUser());
            authorization.AddPolicy(TraconPolicies.Operator, static policy => policy.RequireClaim(HeaderClaimsHandler.RoleClaim, "admin"));
            authorization.AddPolicy(TraconPolicies.Admin, static policy => policy.RequireClaim(HeaderClaimsHandler.RoleClaim, "admin"));
        }
    }

    private static HttpRequestMessage As(
        HttpMethod method,
        string path,
        string tenant,
        bool platform = false,
        string? target = null,
        object? body = null,
        string role = "admin")
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };

        request.Headers.Add(HeaderClaimsHandler.TenantHeader, tenant);
        request.Headers.Add(HeaderClaimsHandler.RoleHeader, role);

        if (platform)
        {
            request.Headers.Add(HeaderClaimsHandler.PlatformHeader, "yes");
        }

        if (target is not null)
        {
            request.Headers.Add(Header, target);
        }

        return request;
    }

    /// <summary>Runs the agent once in <paramref name="tenant"/>, buffered, and returns the run's id.</summary>
    private static async Task<Guid> RunInAsync(TraconTestHost host, string tenant)
    {
        using var request = As(
            HttpMethod.Post,
            $"/tracon/api/agents/{Agent}/run",
            tenant,
            body: new AgentRunRequest { Message = $"hello from {tenant}" });
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", tenant));

        return runs.ShouldHaveSingleItem().Id;
    }

    private static async Task<List<RunRecord>> ListRunsAsync(TraconTestHost host, HttpRequestMessage request)
    {
        using (request)
        {
            using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

            return (await response.Content.ReadFromJsonAsync<List<RunRecord>>(TestContext.Current.CancellationToken)).ShouldNotBeNull();
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(TraconTestHost host, HttpRequestMessage request)
    {
        using (request)
        {
            using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

            return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
    }

    private static string TitleOf(string body) => JsonDocument.Parse(body).RootElement.GetProperty("title").GetString()!;

    // ---- A named identity ------------------------------------------------------------

    [Fact]
    public async Task A_named_identity_switches_on_its_own_header_and_the_default_name_switches_nothing()
    {
        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadWrite,
            tracon: static builder => builder.Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme"));
        await RunInAsync(host, "tenant-b");

        using var named = As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true);
        named.Headers.Add("X-Acme-Target-Tenant", "tenant-b");

        (await ListRunsAsync(host, named)).ShouldHaveSingleItem("the operator reads tenant-b through the identity's header");

        // The default name is an ordinary header here: the request runs in the caller's own tenant, which has no run.
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"))).ShouldBeEmpty();

        using var malformed = As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true);
        malformed.Headers.Add("X-Acme-Target-Tenant", "not a tenant");

        var refused = await SendAsync(host, malformed);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        refused.Body.ShouldContain("'X-Acme-Target-Tenant'");
    }

    // ---- Off (the default) -------------------------------------------------------

    [Fact]
    public void The_mode_is_off_unless_the_installation_opts_in()
        => new TraconEndpointOptions().CrossTenantAccess.ShouldBe(CrossTenantAccessMode.Off);

    [Fact]
    public async Task While_off_even_a_platform_operator_is_refused_and_its_own_tenant_still_answers()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.Off);
        await RunInAsync(host, "tenant-b");

        var other = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        other.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(other.Body).ShouldBe("Cross-tenant access disabled");
        other.Body.ShouldNotContain("hello from tenant-b");

        // Naming the caller's own tenant is no switch at all; the letter case does not make it one.
        var own = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-b", target: "Tenant-B"));
        own.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_single_tenant_installation_refuses_the_header_whatever_the_mode()
    {
        await using var host = await TraconTestHost.StartAsync(
            configureEndpoints: static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadWrite);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs", UriKind.Relative));
        request.Headers.Add(Header, "globex");

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(await response.Content.ReadAsStringAsync()).ShouldBe("Cross-tenant access disabled");
    }

    /// <summary>
    /// The zero-configuration local operator of a host that reads the tenant from a header: the console's own
    /// composition when it runs on the operator's machine.
    /// </summary>
    [Fact]
    public async Task The_local_operator_of_a_header_tenancy_host_reads_another_tenant_page_by_page()
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder
                .AddAgent(TestData.Definition(Agent))
                .UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                }),
            static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly);

        using (var run = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{Agent}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello from tenant-a" }),
        })
        {
            run.Headers.Add("X-Tracon-Tenant", "tenant-a");
            run.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            (await host.Client.SendAsync(run, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        }

        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs?skip=0&take=50", UriKind.Relative));
        request.Headers.Add(Header, "tenant-a");

        (await ListRunsAsync(host, request)).ShouldHaveSingleItem();
    }

    // ---- ReadOnly ----------------------------------------------------------------

    [Fact]
    public async Task Read_only_lets_a_platform_operator_read_the_target_tenants_runs_tree_and_jobs()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);
        var runB = await RunInAsync(host, "tenant-b");
        await RunInAsync(host, "tenant-a");

        var listed = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        listed.ShouldHaveSingleItem().Id.ShouldBe(runB);

        foreach (var path in new[] { $"/tracon/api/runs/{runB}", $"/tracon/api/runs/{runB}/tree", "/tracon/api/jobs" })
        {
            var read = await SendAsync(host, As(HttpMethod.Get, path, "tenant-a", platform: true, target: "tenant-b"));
            read.Status.ShouldBe(HttpStatusCode.OK, $"{path}: {read.Body}");
        }

        // The trace answers the visitor exactly what it answers a member of the tenant (the host keeps no trace here,
        // so both get the same not-found); a filter that dropped the target would answer the visitor differently only
        // when the run exists, which the next assertion shows for the run itself.
        var traceAsMember = await SendAsync(host, As(HttpMethod.Get, $"/tracon/api/runs/{runB}/trace", "tenant-b"));
        var traceAsVisitor = await SendAsync(host, As(HttpMethod.Get, $"/tracon/api/runs/{runB}/trace", "tenant-a", platform: true, target: "tenant-b"));
        traceAsVisitor.Status.ShouldBe(traceAsMember.Status, traceAsVisitor.Body);

        // The same run is not the caller's: without the header it is not found.
        var withoutHeader = await SendAsync(host, As(HttpMethod.Get, $"/tracon/api/runs/{runB}", "tenant-a", platform: true));
        withoutHeader.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(CrossTenantAccessMode.ReadOnly)]
    [InlineData(CrossTenantAccessMode.ReadWrite)]
    [InlineData(CrossTenantAccessMode.Off)]
    public async Task The_target_tenant_header_reads_that_tenants_workspace_only_when_cross_tenant_access_allows_it(CrossTenantAccessMode mode)
    {
        await using var host = await StartAsync(mode);
        var sessions = host.Services.GetRequiredService<ISessionStore>();

        using (AmbientTenantScope.Begin("tenant-b"))
        {
            await sessions.SaveAsync(new SessionRecord
            {
                Id = "shared-session",
                AgentName = Agent,
                State = JsonDocument.Parse("{}").RootElement.Clone(),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                TenantId = "tenant-b",
            });
        }

        // MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as the product code.
#pragma warning disable MAAI001
        await host.Services.GetRequiredService<Microsoft.Agents.AI.AgentFileStore>()
            .WriteAsync(SessionWorkspacePaths.AgentRoot("tenant-b", "shared-session", Agent) + "/notes.md", "kept in tenant-b");
#pragma warning restore MAAI001

        const string Listing = "/tracon/api/sessions/shared-session/workspace";
        var file = $"/tracon/api/sessions/shared-session/workspace/file?agent={Agent}&path=notes.md";

        var listed = await SendAsync(host, As(HttpMethod.Get, Listing, "tenant-a", platform: true, target: "tenant-b"));
        var read = await SendAsync(host, As(HttpMethod.Get, file, "tenant-a", platform: true, target: "tenant-b"));

        if (mode == CrossTenantAccessMode.Off)
        {
            listed.Status.ShouldBe(HttpStatusCode.Forbidden);
            read.Status.ShouldBe(HttpStatusCode.Forbidden);
            read.Body.ShouldNotContain("kept in tenant-b");

            return;
        }

        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Body);
        JsonDocument.Parse(listed.Body).RootElement.GetProperty("totalFiles").GetInt32().ShouldBe(1);
        read.Status.ShouldBe(HttpStatusCode.OK, read.Body);
        read.Body.ShouldBe("kept in tenant-b");

        // Without the header the caller's own tenant answers, and it has no such session.
        var own = await SendAsync(host, As(HttpMethod.Get, Listing, "tenant-a", platform: true));
        own.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Read_only_streams_the_target_tenants_events_for_the_whole_stream()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);
        var runB = await RunInAsync(host, "tenant-b");

        var streamed = await SendAsync(
            host,
            As(HttpMethod.Get, $"/tracon/api/runs/{runB}/events", "tenant-a", platform: true, target: "tenant-b"));

        streamed.Status.ShouldBe(HttpStatusCode.OK, streamed.Body);
        streamed.Body.ShouldContain("hello from tenant-b");
        streamed.Body.ShouldContain("event: run.completed", Case.Sensitive);
    }

    public static TheoryData<string, string, object?> Mutations => new()
    {
        { "POST", "/tracon/api/runs/{run}/cancel", null },
        { "POST", $"/tracon/api/agents/{Agent}/run", new { message = "should not run" } },
        { "DELETE", "/tracon/api/sessions/{session}", null },
        { "PUT", $"/tracon/api/agents/{Agent}", TestData.Definition(Agent) },
    };

    [Theory]
    [MemberData(nameof(Mutations))]
    public async Task Read_only_refuses_every_method_but_GET_and_HEAD(string method, string path, object? body)
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);
        var runB = await RunInAsync(host, "tenant-b");

        var refused = await SendAsync(
            host,
            As(new HttpMethod(method), path.Replace("{run}", runB.ToString(), StringComparison.Ordinal)
                    .Replace("{session}", Guid.NewGuid().ToString(), StringComparison.Ordinal),
                "tenant-a",
                platform: true,
                target: "tenant-b",
                body: body));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
        TitleOf(refused.Body).ShouldBe("Cross-tenant access is read-only");

        // Nothing ran in the target tenant.
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-b"))).ShouldHaveSingleItem();
    }

    // ---- Who may switch -----------------------------------------------------------

    [Fact]
    public async Task A_caller_without_platform_authority_is_refused()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite);
        await RunInAsync(host, "tenant-b");

        var refused = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", target: "tenant-b"));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(refused.Body).ShouldBe("Platform authority required");
        refused.Body.ShouldNotContain("hello from tenant-b");
    }

    [Fact]
    public async Task A_missing_platform_policy_denies_every_claims_caller()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite, registerPlatformPolicy: false);

        var refused = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        refused.Body.ShouldContain("platform administrator authorization policy");
    }

    [Fact]
    public async Task An_api_key_needs_the_platform_scope_to_switch()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);
        var runB = await RunInAsync(host, "tenant-b");

        var reader = await CreateKeyAsync(host, "tenant-a", platform: false, "RunsRead");
        var platformReader = await CreateKeyAsync(host, "tenant-a", platform: true, "RunsRead", "PlatformAdmin");

        using (var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs", UriKind.Relative)))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", reader);
            request.Headers.Add(Header, "tenant-b");

            using var refused = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).ShouldNotContain("hello from tenant-b");
        }

        var request2 = new HttpRequestMessage(HttpMethod.Get, new Uri("/tracon/api/runs", UriKind.Relative));
        request2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", platformReader);
        request2.Headers.Add(Header, "tenant-b");

        (await ListRunsAsync(host, request2)).ShouldHaveSingleItem().Id.ShouldBe(runB);
    }

    private static async Task<string> CreateKeyAsync(TraconTestHost host, string tenant, bool platform, params string[] scopes)
    {
        using var request = As(HttpMethod.Post, "/tracon/api/api-keys", tenant, platform: platform, body: new { name = "k", scopes });
        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return (await response.Content.ReadFromJsonAsync<ApiKeyCreationResult>()).ShouldNotBeNull().PlaintextKey;
    }

    // ---- ReadWrite ----------------------------------------------------------------

    [Fact]
    public async Task Read_write_lets_the_operator_change_the_target_tenant_and_the_audit_trail_names_the_operator()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite, registerRolePolicies: true);

        var saved = await SendAsync(
            host,
            As(HttpMethod.Post, "/tracon/api/agents", "tenant-a", platform: true, target: "tenant-b", body: TestData.Definition("visited-agent")));
        saved.Status.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);

        (await DefinitionInAsync(host, "tenant-b", "visited-agent")).ShouldNotBeNull();
        (await DefinitionInAsync(host, "tenant-a", "visited-agent")).ShouldBeNull();

        var entries = await host.Services.GetRequiredService<IAuditLog>()
            .QueryAsync(new AuditQuery { TenantId = "tenant-b" }, TestContext.Current.CancellationToken);
        entries.ShouldNotBeEmpty();
        entries.ShouldAllBe(static entry => entry.Actor == HeaderClaimsHandler.PlatformUser);
    }

    [Fact]
    public async Task Read_write_still_applies_the_endpoints_role_policy()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite, registerRolePolicies: true);

        var refused = await SendAsync(
            host,
            As(HttpMethod.Post, "/tracon/api/agents", "tenant-a", platform: true, target: "tenant-b", body: TestData.Definition("visited-agent"), role: "reader"));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        (await DefinitionInAsync(host, "tenant-b", "visited-agent")).ShouldBeNull();
    }

    private static async Task<AgentDefinition?> DefinitionInAsync(TraconTestHost host, string tenant, string name)
    {
        using (AmbientTenantScope.Begin(tenant))
        {
            return await host.Services.GetRequiredService<IAgentDefinitionStore>().GetAsync(name, TestContext.Current.CancellationToken);
        }
    }

    // ---- Input ------------------------------------------------------------------

    public static TheoryData<string> MalformedValues => new()
    {
        "../tenant-b",
        "tenant b",
        "tenant-b,tenant-c",
        new string('a', 65),
    };

    [Theory]
    [MemberData(nameof(MalformedValues))]
    public async Task A_malformed_value_answers_400_and_is_not_repeated(string value)
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite);

        var refused = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: value));

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        TitleOf(refused.Body).ShouldBe("Target tenant header malformed");
        refused.Body.ShouldNotContain(value);
        host.Logs.Entries.ShouldNotContain(entry => entry.Contains(value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_header_sent_twice_answers_400()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadWrite);

        var request = As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b");
        request.Headers.Add(Header, "tenant-c");

        var refused = await SendAsync(host, request);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_tenant_outside_the_allow_list_is_refused()
    {
        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadWrite,
            tenancy: static options =>
            {
                options.AllowedTenants.Add("tenant-a");
                options.AllowedTenants.Add("tenant-b");
            });

        var allowed = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        allowed.Status.ShouldBe(HttpStatusCode.OK);

        var refused = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-c"));
        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(refused.Body).ShouldBe("Tenant rejected");
    }

    // ---- Concurrency --------------------------------------------------------------

    [Fact]
    public async Task Concurrent_requests_for_two_target_tenants_keep_their_own_tenant()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);
        var runA = await RunInAsync(host, "tenant-a");
        var runB = await RunInAsync(host, "tenant-b");

        var work = Enumerable.Range(0, 16).Select(async index =>
        {
            var (target, expected) = index % 2 == 0 ? ("tenant-a", runA) : ("tenant-b", runB);

            var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-c", platform: true, target: target));
            runs.ShouldHaveSingleItem().Id.ShouldBe(expected);

            var stream = await SendAsync(host, As(HttpMethod.Get, $"/tracon/api/runs/{expected}/events", "tenant-c", platform: true, target: target));
            stream.Body.ShouldContain($"hello from {target}");
        });

        await Task.WhenAll(work);
    }

    // ---- The caller's rights are decided in the caller's own tenant -----------------

    /// <summary>
    /// A host whose authorization requirements read the ambient tenant: its grants are per tenant, so inside the target
    /// tenant the platform operator's grant is not found. The platform and management policies below succeed only outside
    /// a target tenant scope, which is what an ABP-style permission store answers for a host-level grant. They are two
    /// grants: the platform claim lets the caller into another tenant, the admin role is the session management policy.
    /// </summary>
    private static Task<TraconTestHost> StartWithTenantBoundGrantsAsync(bool ownership = true)
        => StartAsync(
            CrossTenantAccessMode.ReadOnly,
            registerPlatformPolicy: false,
            services: collection =>
            {
                collection.AddAuthorizationBuilder()
                    .AddPolicy(TraconPolicies.PlatformAdmin, static policy => policy.RequireAssertion(static context =>
                        context.User.HasClaim(HeaderClaimsHandler.PlatformClaim, "yes") && AmbientTenantScope.Current is null))
                    .AddPolicy(TraconPolicies.Operator, static policy => policy.RequireAssertion(static context =>
                        context.User.HasClaim(HeaderClaimsHandler.RoleClaim, "admin") && AmbientTenantScope.Current is null));

                if (ownership)
                {
                    collection.Configure<TraconSessionOwnershipOptions>(static options => options.Enabled = true);
                    collection.AddHttpContextAccessor();
                    collection.Replace(ServiceDescriptor.Singleton<IRunAttributionContext, ClaimsAttribution>());
                }
            });

    [Fact]
    public async Task A_platform_operator_whose_grants_are_per_tenant_keeps_its_authority_inside_the_target()
    {
        await using var host = await StartWithTenantBoundGrantsAsync();

        var visiting = JsonDocument.Parse(
            (await SendAsync(host, As(HttpMethod.Get, "/tracon/api/tenants/current", "tenant-a", platform: true, target: "tenant-b"))).Body).RootElement;
        visiting.GetProperty("canSwitchTenant").GetBoolean().ShouldBeTrue("the switch was decided in the caller's own tenant");
        visiting.GetProperty("crossTenantAccess").GetString().ShouldBe("ReadOnly");

        // A route that names a tenant asks the same question again, inside the target.
        var quotas = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/tenants/tenant-b/quotas", "tenant-a", platform: true, target: "tenant-b"));
        quotas.Status.ShouldBe(HttpStatusCode.OK, quotas.Body);
    }

    [Fact]
    public async Task A_platform_operator_lists_the_targets_sessions_but_does_not_open_one_a_user_owns()
    {
        await using var host = await StartWithTenantBoundGrantsAsync();

        using (var run = As(
                   HttpMethod.Post,
                   $"/tracon/api/agents/{Agent}/run",
                   "tenant-b",
                   body: new AgentRunRequest { Message = "hello from tenant-b", SessionId = "s-owned" }))
        {
            run.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var started = await host.Client.SendAsync(run, TestContext.Current.CancellationToken);
            started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var listed = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/sessions", "tenant-a", platform: true, target: "tenant-b"));
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Body);
        listed.Body.ShouldContain("s-owned", Case.Sensitive, "the management policy was satisfied in the caller's own tenant");

        // The owner boundary is not a management right: the conversation stays its owner's, as it is inside the tenant.
        var opened = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/sessions/s-owned", "tenant-a", platform: true, target: "tenant-b"));
        opened.Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_platform_operator_without_the_management_policy_gets_a_narrowed_listing_on_a_visit()
    {
        await using var host = await StartWithTenantBoundGrantsAsync();

        using (var run = As(
                   HttpMethod.Post,
                   $"/tracon/api/agents/{Agent}/run",
                   "tenant-b",
                   body: new AgentRunRequest { Message = "hello from tenant-b", SessionId = "s-owned" }))
        {
            run.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var started = await host.Client.SendAsync(run, TestContext.Current.CancellationToken);
            started.StatusCode.ShouldBe(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        // Platform authority lets the caller into the tenant; it is not the session management policy. A caller that
        // does not satisfy that policy in its own tenant gets what it would get there: its own sessions, here none.
        var listed = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/sessions", "tenant-a", platform: true, target: "tenant-b", role: "reader"));
        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Body);
        listed.Body.ShouldNotContain("s-owned", Case.Sensitive);
    }

    [Fact]
    public async Task A_cross_tenant_request_to_a_route_naming_a_different_tenant_is_evaluated_consistently()
    {
        await using var host = await StartWithTenantBoundGrantsAsync();

        // Route names tenant-c while target header names tenant-b; platform authority is granted in own tenant.
        var result = await SendAsync(
            host,
            As(HttpMethod.Get, "/tracon/api/tenants/tenant-c/quotas", "tenant-a", platform: true, target: "tenant-b"));

        result.Status.ShouldBe(HttpStatusCode.OK, result.Body);
    }

    [Fact]
    public async Task A_throwing_session_management_policy_does_not_log_an_error_on_a_non_session_cross_tenant_request()
    {
        using var logs = new RecordingLoggerProvider();

        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadOnly,
            services: collection =>
            {
                collection.Configure<TraconSessionOwnershipOptions>(static options =>
                {
                    options.Enabled = true;
                    options.ManagementPolicy = "ThrowingSessionPolicy";
                });
                collection.AddAuthorizationBuilder()
                    .AddPolicy("ThrowingSessionPolicy", static policy => policy.RequireAssertion(
                        (Func<Microsoft.AspNetCore.Authorization.AuthorizationHandlerContext, bool>)(static _ =>
                            throw new InvalidOperationException("policy boom"))));
                collection.AddLogging(logging => logging.AddProvider(logs));
            });

        var result = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        result.Status.ShouldBe(HttpStatusCode.OK, result.Body);

        logs.Entries.ShouldNotContain(static entry => entry.Contains(SessionOwnershipGate.LoggerCategory, StringComparison.Ordinal));
    }

    // ---- /api/tenants/current -----------------------------------------------------

    [Fact]
    public async Task Current_tenant_names_the_target_and_the_callers_own_tenant()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly);

        var visiting = JsonDocument.Parse(
            (await SendAsync(host, As(HttpMethod.Get, "/tracon/api/tenants/current", "tenant-a", platform: true, target: "tenant-b"))).Body).RootElement;
        visiting.GetProperty("tenantId").GetString().ShouldBe("tenant-b");
        visiting.GetProperty("ownTenantId").GetString().ShouldBe("tenant-a");
        visiting.GetProperty("canSwitchTenant").GetBoolean().ShouldBeTrue();
        visiting.GetProperty("crossTenantAccess").GetString().ShouldBe("ReadOnly");

        var member = JsonDocument.Parse(
            (await SendAsync(host, As(HttpMethod.Get, "/tracon/api/tenants/current", "tenant-a"))).Body).RootElement;
        member.GetProperty("tenantId").GetString().ShouldBe("tenant-a");
        member.GetProperty("ownTenantId").GetString().ShouldBe("tenant-a");
        member.GetProperty("canSwitchTenant").GetBoolean().ShouldBeFalse();

        // A caller without platform authority does not learn the installation's setting.
        member.GetProperty("crossTenantAccess").GetString().ShouldBe("Off");
    }

    [Fact]
    public async Task Current_tenant_says_no_switch_while_off()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.Off);

        var current = JsonDocument.Parse(
            (await SendAsync(host, As(HttpMethod.Get, "/tracon/api/tenants/current", "tenant-a", platform: true))).Body).RootElement;

        current.GetProperty("canSwitchTenant").GetBoolean().ShouldBeFalse();
        current.GetProperty("crossTenantAccess").GetString().ShouldBe("Off");
    }

    // ---- Surfaces other than the management API ------------------------------------

    public static TheoryData<string, string> ExternalSurfaces => new()
    {
        { "/tracon/v1/responses", """{"model":"kod-agent","input":"hi"}""" },
        { "/tracon/v1/chat/completions", """{"model":"kod-agent","messages":[{"role":"user","content":"hi"}]}""" },
        { $"/tracon/a2a/{Agent}", """{"jsonrpc":"2.0","id":1,"method":"SendMessage","params":{"message":{"role":"ROLE_USER","parts":[{"text":"hi"}],"messageId":"m1"}}}""" },
        { "/tracon/mcp", """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""" },
    };

    [Theory]
    [MemberData(nameof(ExternalSurfaces))]
    public async Task Every_other_surface_refuses_a_header_naming_another_tenant(string path, string body)
    {
        await using var host = await StartAsync(
            CrossTenantAccessMode.ReadWrite,
            tracon: static builder => builder
                .UseA2A(static options => options.ExposedAgents.Add(Agent))
                .UseMcpServer(static options => options.ExposedAgents.Add(Agent)),
            afterMap: static app =>
            {
                app.MapTraconA2A();
                app.MapTraconMcpServer();
            });

        var request = As(HttpMethod.Post, path, "tenant-a", platform: true, target: "tenant-b");
        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var refused = await SendAsync(host, request);

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
        refused.Body.ShouldNotContain("Echo: hi");
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-b"))).ShouldBeEmpty();
    }

    // ---- An application's own tenant context ------------------------------------------

    /// <summary>
    /// 🚨 An application that binds its own tenant context and never calls <c>UseTenancy</c> separates tenants too. The
    /// platform check used to ask whether <c>UseTenancy</c> had switched tenancy on, so its claims-based Admin of one
    /// tenant passed straight through to another tenant's provider binding.
    /// </summary>
    [Fact]
    public async Task With_an_application_tenant_context_a_claims_caller_needs_the_platform_policy()
    {
        await using var host = await StartWithApplicationContextAsync(honoursAmbient: true, registerPlatformPolicy: false);

        var binding = await SendAsync(
            host,
            As(HttpMethod.Put, "/tracon/api/tenants/tenant-b/providers/openai", "tenant-a",
                body: new { apiKeyConfigurationName = "Tracon:ProviderKeys:tenant-b:OpenAI" }));
        binding.Status.ShouldBe(HttpStatusCode.Forbidden);
        (await host.Services.GetRequiredService<ITenantProviderBindingStore>().ListAsync("tenant-b")).ShouldBeEmpty();

        var switched = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        switched.Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task With_an_application_tenant_context_that_honours_the_ambient_scope_the_switch_works()
    {
        await using var host = await StartWithApplicationContextAsync(honoursAmbient: true, registerPlatformPolicy: true);
        var runB = await RunInAsync(host, "tenant-b");

        var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        runs.ShouldHaveSingleItem().Id.ShouldBe(runB);
    }

    [Fact]
    public async Task An_application_tenant_context_that_ignores_the_ambient_scope_is_refused_not_run_in_the_callers_tenant()
    {
        await using var host = await StartWithApplicationContextAsync(honoursAmbient: false, registerPlatformPolicy: true);
        await RunInAsync(host, "tenant-a");

        var refused = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(refused.Body).ShouldBe("Cross-tenant access unavailable");
        refused.Body.ShouldNotContain("hello from tenant-a");
    }

    // ---- The application's own tenant scope ----------------------------------------------

    /// <summary>
    /// 🚨 A run the operator starts in another tenant runs the application's code (here a run event sink) while it runs.
    /// That code reads the application's own tenant scope, which Tracon's ambient scope does not change: without the bridge
    /// it saw the operator's tenant while Tracon recorded the run in the target. The streamed run is the case the endpoint
    /// filter alone cannot serve, because the run executes while the result is written.
    /// </summary>
    [Fact]
    public async Task Read_write_opens_the_applications_tenant_scope_for_the_endpoint_and_the_streamed_run()
    {
        var sink = new ApplicationTenantSink();
        var gate = new ApplicationTenantGate();
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadWrite,
            services =>
            {
                services.AddSingleton<IHostTenantScope>(new ApplicationTenantScope());
                services.AddSingleton<IRunEventSink>(sink);
                services.Replace(ServiceDescriptor.Singleton<IRunAuthorizationHandler>(gate));
            });

        using (var buffered = As(
                   HttpMethod.Post,
                   $"/tracon/api/agents/{Agent}/run",
                   "tenant-a",
                   platform: true,
                   target: "tenant-b",
                   body: new AgentRunRequest { Message = "buffered" }))
        {
            buffered.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            (await SendAsync(host, buffered)).Status.ShouldBe(HttpStatusCode.OK);
        }

        var streamed = await SendAsync(
            host,
            As(HttpMethod.Post, $"/tracon/api/agents/{Agent}/run", "tenant-a", platform: true, target: "tenant-b",
                body: new AgentRunRequest { Message = "streamed" }));
        streamed.Status.ShouldBe(HttpStatusCode.OK);
        streamed.Body.ShouldContain("event: done");

        // The run gate is asked in the endpoint's own body, before any result is written: the filter's scope serves it.
        gate.Seen.ShouldBe([("tenant-b", "tenant-b"), ("tenant-b", "tenant-b")]);
        sink.TenantsAtCompletion.ShouldBe(["tenant-b", "tenant-b"]);
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-b"))).Count.ShouldBe(2);
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task Read_write_without_the_applications_tenant_scope_refuses_a_change_and_still_reads()
    {
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadWrite);
        var runB = await RunInAsync(host, "tenant-b");

        var refused = await SendAsync(
            host,
            As(HttpMethod.Post, $"/tracon/api/agents/{Agent}/run", "tenant-a", platform: true, target: "tenant-b",
                body: new AgentRunRequest { Message = "change" }));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(refused.Body).ShouldBe("Cross-tenant write unavailable");
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a"))).ShouldBeEmpty();

        var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));
        runs.ShouldHaveSingleItem().Id.ShouldBe(runB);
    }

    [Fact]
    public async Task An_application_tenant_scope_that_throws_answers_500_without_its_text()
    {
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadOnly,
            static services => services.AddSingleton<IHostTenantScope>(new ThrowingTenantScope()));

        var failed = await SendAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        failed.Status.ShouldBe(HttpStatusCode.InternalServerError);
        failed.Body.ShouldNotContain(ThrowingTenantScope.Detail);
        host.Logs.AllText.ShouldContain("The host tenant scope could not be opened for a cross-tenant request.");
    }

    [Fact]
    public async Task Two_operators_in_two_target_tenants_at_once_each_run_in_their_own_application_tenant()
    {
        var gate = new ApplicationTenantGate();
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadWrite,
            services =>
            {
                services.AddSingleton<IHostTenantScope>(new ApplicationTenantScope());
                services.Replace(ServiceDescriptor.Singleton<IRunAuthorizationHandler>(gate));
            });

        var runs = Enumerable.Range(0, 6)
            .Select(index => index % 2 == 0 ? "tenant-b" : "tenant-c")
            .Select(target => SendAsync(
                host,
                As(HttpMethod.Post, $"/tracon/api/agents/{Agent}/run", "tenant-a", platform: true, target: target,
                    body: new AgentRunRequest { Message = target })));

        foreach (var answer in await Task.WhenAll(runs))
        {
            answer.Status.ShouldBe(HttpStatusCode.OK);
        }

        gate.Seen.Count.ShouldBe(6);
        gate.Seen.ShouldAllBe(static seen => seen.Tracon == seen.Application);
    }

    /// <summary>
    /// 🚨 A tenant context that reads the application's own scope, not Tracon's ambient one (the framework's current
    /// tenant), answers the target only once that scope is open. It is asked after the bridge opens, as on the job worker;
    /// asked before, it was refused although the application had registered the bridge.
    /// </summary>
    [Fact]
    public async Task A_tenant_context_that_reads_the_applications_own_scope_works_through_the_bridge()
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder.AddAgent(TestData.Definition(Agent)),
            static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadWrite,
            static services =>
            {
                services.AddHttpContextAccessor();
                services.AddSingleton<IHostTenantScope>(new ApplicationTenantScope());
                services.AddSingleton<ITenantContext>(provider =>
                    new ApplicationScopeTenantContext(provider.GetRequiredService<IHttpContextAccessor>()));
                AddClaimsAuthentication(services, registerPlatformPolicy: true, registerRolePolicies: false);
            });
        var runB = await RunInAsync(host, "tenant-b");

        var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        runs.ShouldHaveSingleItem().Id.ShouldBe(runB);
    }

    [Fact]
    public async Task An_application_tenant_scope_that_cannot_be_closed_is_logged_and_the_answer_stands()
    {
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadOnly,
            static services => services.AddSingleton<IHostTenantScope>(new UnclosableTenantScope()));
        var runB = await RunInAsync(host, "tenant-b");

        var runs = await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-a", platform: true, target: "tenant-b"));

        runs.ShouldHaveSingleItem().Id.ShouldBe(runB);
        host.Logs.AllText.ShouldContain("The host tenant scope could not be closed after a cross-tenant request.");
    }

    [Fact]
    public async Task A_streamed_result_whose_application_scope_cannot_be_opened_answers_500_and_runs_nothing()
    {
        var scope = new SecondCallFailingTenantScope();
        await using var host = await StartWithApplicationContextAsync(
            honoursAmbient: true,
            registerPlatformPolicy: true,
            CrossTenantAccessMode.ReadWrite,
            services => services.AddSingleton<IHostTenantScope>(scope));

        var failed = await SendAsync(
            host,
            As(HttpMethod.Post, $"/tracon/api/agents/{Agent}/run", "tenant-a", platform: true, target: "tenant-b",
                body: new AgentRunRequest { Message = "streamed" }));

        failed.Status.ShouldBe(HttpStatusCode.InternalServerError);
        failed.Body.ShouldNotContain(SecondCallFailingTenantScope.Detail);
        (await ListRunsAsync(host, As(HttpMethod.Get, "/tracon/api/runs", "tenant-b"))).ShouldBeEmpty();
    }

    // ---- Quotas of another tenant -----------------------------------------------------------

    /// <summary>
    /// A quota is the limit the platform puts on a tenant. The route names the tenant, so a platform operator manages it
    /// while the console visits read-only; the target tenant header still admits no change.
    /// </summary>
    [Fact]
    public async Task Read_only_lets_a_platform_operator_write_a_quota_through_the_route_but_not_through_the_header()
    {
        await using var host = await StartAsync(CrossTenantAccessMode.ReadOnly, registerRolePolicies: true);
        var quotas = host.Services.GetRequiredService<IQuotaStore>();

        var routed = await SendAsync(
            host,
            As(HttpMethod.Put, "/tracon/api/tenants/tenant-b/quotas", "tenant-a", platform: true, body: new { maxRuns = 5 }));
        routed.Status.ShouldBe(HttpStatusCode.OK, routed.Body);
        (await quotas.ListAsync("tenant-b", TestContext.Current.CancellationToken)).ShouldHaveSingleItem().MaxRuns.ShouldBe(5);
        (await quotas.ListAsync("tenant-a", TestContext.Current.CancellationToken)).ShouldBeEmpty();

        var headed = await SendAsync(
            host,
            As(HttpMethod.Put, "/tracon/api/quotas", "tenant-a", platform: true, target: "tenant-b", body: new { maxRuns = 9 }));
        headed.Status.ShouldBe(HttpStatusCode.Forbidden);
        TitleOf(headed.Body).ShouldBe("Cross-tenant access is read-only");

        var notPlatform = await SendAsync(
            host,
            As(HttpMethod.Put, "/tracon/api/tenants/tenant-b/quotas", "tenant-a", body: new { maxRuns = 1 }));
        notPlatform.Status.ShouldBe(HttpStatusCode.Forbidden);
        (await quotas.ListAsync("tenant-b", TestContext.Current.CancellationToken)).ShouldHaveSingleItem().MaxRuns.ShouldBe(5);
    }

    private static Task<TraconTestHost> StartWithApplicationContextAsync(
        bool honoursAmbient,
        bool registerPlatformPolicy,
        CrossTenantAccessMode mode = CrossTenantAccessMode.ReadOnly,
        Action<IServiceCollection>? services = null)
        => TraconTestHost.StartAsync(
            static builder => builder.AddAgent(TestData.Definition(Agent)),
            options => options.CrossTenantAccess = mode,
            collection =>
            {
                collection.AddHttpContextAccessor();
                collection.AddSingleton<ITenantContext>(provider =>
                    new ClaimTenantContext(provider.GetRequiredService<IHttpContextAccessor>(), honoursAmbient));
                AddClaimsAuthentication(collection, registerPlatformPolicy, registerRolePolicies: false);
                services?.Invoke(collection);
            });

    /// <summary>The application's own tenant scope: an <c>AsyncLocal</c> its code reads, the way a framework keeps its current tenant.</summary>
    private sealed class ApplicationTenantScope : IHostTenantScope
    {
        private static readonly AsyncLocal<string?> Slot = new();

        public static string? Current => Slot.Value;

        public IDisposable? Begin(string tenantId)
        {
            var previous = Slot.Value;
            Slot.Value = tenantId;

            return new Restore(previous);
        }

        private sealed class Restore(string? previous) : IDisposable
        {
            public void Dispose() => Slot.Value = previous;
        }
    }

    /// <summary>Application code that runs inside a run: it notes the application's tenant when the run completes.</summary>
    private sealed class ApplicationTenantSink : IRunEventSink
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _tenants = new();

        public IReadOnlyList<string> TenantsAtCompletion => [.. _tenants];

        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.Type == RunEventType.RunCompleted)
            {
                _tenants.Enqueue(ApplicationTenantScope.Current ?? "(none)");
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingTenantScope : IHostTenantScope
    {
        public const string Detail = "application-scope-detail-not-for-the-client";

        public IDisposable? Begin(string tenantId) => throw new InvalidOperationException(Detail);
    }

    /// <summary>A run gate of the application: it notes Tracon's tenant and the application's tenant of every question.</summary>
    private sealed class ApplicationTenantGate : IRunAuthorizationHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Tracon, string Application)> _seen = new();

        public IReadOnlyList<(string Tracon, string Application)> Seen => [.. _seen];

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            _seen.Enqueue((request.TenantId, ApplicationTenantScope.Current ?? "(none)"));

            return ValueTask.FromResult(RunAuthorizationResult.Allow());
        }

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(RunAuthorizationResult.Allow());
    }

    /// <summary>A tenant context that reads only the application's own scope, then the caller's claim, as a framework's does.</summary>
    private sealed class ApplicationScopeTenantContext(IHttpContextAccessor accessor) : ITenantContext
    {
        public string TenantId
            => ApplicationTenantScope.Current
               ?? accessor.HttpContext?.User.FindFirst(HeaderClaimsHandler.TenantClaim)?.Value
               ?? "default";
    }

    private sealed class UnclosableTenantScope : IHostTenantScope
    {
        public IDisposable? Begin(string tenantId) => new Unclosable();

        private sealed class Unclosable : IDisposable
        {
            public void Dispose() => throw new InvalidOperationException("The application's scope cannot be closed.");
        }
    }

    /// <summary>Opens for the endpoint and fails when the streamed result asks again.</summary>
    private sealed class SecondCallFailingTenantScope : IHostTenantScope
    {
        public const string Detail = "second-call-detail-not-for-the-client";

        private int _calls;

        public IDisposable? Begin(string tenantId)
            => Interlocked.Increment(ref _calls) > 1 ? throw new InvalidOperationException(Detail) : null;
    }

    /// <summary>The tenant context an application writes itself: the tenant is a claim of the caller.</summary>
    private sealed class ClaimTenantContext(IHttpContextAccessor accessor, bool honoursAmbient) : ITenantContext
    {
        public string TenantId
            => (honoursAmbient ? AmbientTenantScope.Current : null)
               ?? accessor.HttpContext?.User.FindFirst(HeaderClaimsHandler.TenantClaim)?.Value
               ?? "default";
    }

    /// <summary>The caller's own identity, read from its claims: the owner a session records.</summary>
    private sealed class ClaimsAttribution(IHttpContextAccessor accessor) : IRunAttributionContext
    {
        public string? UserId => accessor.HttpContext?.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>
    /// Authenticates every request; the tenant, the platform marker and the role come from test headers, so one host can
    /// play several callers.
    /// </summary>
    private sealed class HeaderClaimsHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TargetTenantClaims";
        public const string TenantClaim = "tracon_tenant";
        public const string PlatformClaim = "tracon_platform";
        public const string RoleClaim = "tracon_role";
        public const string TenantHeader = "X-Test-Claim-Tenant";
        public const string PlatformHeader = "X-Test-Claim-Platform";
        public const string RoleHeader = "X-Test-Claim-Role";
        public const string PlatformUser = "platform-operator";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var platform = Request.Headers[PlatformHeader].ToString() is { Length: > 0 } marker ? marker : null;
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, platform is null ? "tenant-user" : PlatformUser),
                new(ClaimTypes.NameIdentifier, platform is null ? "tenant-user" : PlatformUser),
            };

            if (Request.Headers[TenantHeader].ToString() is { Length: > 0 } tenant)
            {
                claims.Add(new Claim(TenantClaim, tenant));
            }

            if (platform is not null)
            {
                claims.Add(new Claim(PlatformClaim, platform));
            }

            if (Request.Headers[RoleHeader].ToString() is { Length: > 0 } role)
            {
                claims.Add(new Claim(RoleClaim, role));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
        }
    }
}
