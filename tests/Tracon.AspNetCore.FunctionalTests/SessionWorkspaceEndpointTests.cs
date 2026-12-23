using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

// MAAI001: AgentFileStore is marked "evaluation purposes only" - the same rationale as AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The two endpoints that read a session's workspace: the listing with its quota and the text of one file. They answer only
/// a caller who may read the session, never leave the session's directory, and count the quota the way a write does.
/// </summary>
/// <remarks>
/// <para>
/// Functional on purpose: the claims cross the HTTP boundary (the gates, the 404 bodies, the headers of the file) and the
/// store (the directory of the session, the tenant of the path). The files are written straight into the host's store
/// under the stored path, as a run would have left them; no model is needed.
/// </para>
/// <para>
/// The identity is switched per request (<see cref="SwitchableAttribution"/>), so two users share one host and one store.
/// </para>
/// </remarks>
public sealed class SessionWorkspaceEndpointTests
{
    private const string Tenant = "default";
    private const string Agent = "drafter";

    // ---- The listing ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Files_of_every_agent_are_listed_in_ordinal_agent_then_path_order()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        // Names that differ only in letter case would be one file in the in-memory store, which compares paths without
        // case; the order of upper case, '-' and '_' is what ordinal comparison decides and a collation would not.
        await WriteAsync(host, "s1", "reviewer", "notes.md", "beta");
        await WriteAsync(host, "s1", "Zeta", "b.md", "x");
        await WriteAsync(host, "s1", Agent, "a_b.md", "\u00E9\u20AC");
        await WriteAsync(host, "s1", Agent, "a-b.md", "y");
        await WriteAsync(host, "s1", Agent, "B.md", "alpha");
        await WriteAsync(host, "s2", Agent, "other-session.md", "z");

        var workspace = await ListAsync(host, "s1");

        workspace.GetProperty("sessionId").GetString().ShouldBe("s1");
        workspace.GetProperty("totalFiles").GetInt32().ShouldBe(5);
        Files(workspace).ShouldBe(
        [
            ("Zeta", "b.md", 1L),
            (Agent, "B.md", 5L),
            (Agent, "a-b.md", 1L),
            (Agent, "a_b.md", 5L),
            ("reviewer", "notes.md", 4L),
        ]);
        workspace.GetProperty("files")[0].GetProperty("updatedAt").ValueKind.ShouldBe(JsonValueKind.String, "the in-memory store keeps the time of the last write");
    }

    [Fact]
    public async Task Paging_clamps_take_and_keeps_the_total()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");

        for (var i = 0; i < 3; i++)
        {
            await WriteAsync(host, "s1", Agent, $"file-{i}.md", "x");
        }

        var second = await ListAsync(host, "s1", "?skip=1&take=1");
        Files(second).Select(static file => file.Path).ShouldBe(["file-1.md"]);
        second.GetProperty("totalFiles").GetInt32().ShouldBe(3);

        (await ListAsync(host, "s1", "?take=0")).GetProperty("files").GetArrayLength().ShouldBe(1, "a take below 1 is clamped to 1, not refused");
        (await ListAsync(host, "s1", "?take=100000")).GetProperty("files").GetArrayLength().ShouldBe(3);
        (await ListAsync(host, "s1", "?skip=-5")).GetProperty("files").GetArrayLength().ShouldBe(3);
        (await ListAsync(host, "s1", "?skip=10")).GetProperty("totalFiles").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task Take_is_clamped_to_five_hundred()
    {
        await using var host = await StartAsync(configureServices: static services =>
            services.Configure<TraconWorkspaceOptions>(static options => options.MaxSessionBytes = 10_000_000));
        await SeedSessionAsync(host, "s1");
        var store = host.Services.GetRequiredService<AgentFileStore>();

        for (var i = 0; i < 501; i++)
        {
            await store.WriteAsync($"{SessionWorkspacePaths.AgentRoot(Tenant, "s1", Agent)}/f{i:D3}.md", "x");
        }

        var page = await ListAsync(host, "s1", "?take=1000");

        page.GetProperty("files").GetArrayLength().ShouldBe(500);
        page.GetProperty("totalFiles").GetInt32().ShouldBe(501);
    }

    [Fact]
    public async Task A_session_with_no_files_lists_an_empty_workspace_with_its_usage()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s2", Agent, "notes.md", "another session");

        var workspace = await ListAsync(host, "s1");

        workspace.GetProperty("files").GetArrayLength().ShouldBe(0);
        workspace.GetProperty("totalFiles").GetInt32().ShouldBe(0);

        var usage = workspace.GetProperty("usage");
        var defaults = new TraconWorkspaceOptions();
        usage.GetProperty("sessionFiles").GetInt32().ShouldBe(0);
        usage.GetProperty("sessionBytes").GetInt64().ShouldBe(0);
        usage.GetProperty("maxSessionBytes").GetInt64().ShouldBe(defaults.MaxSessionBytes);
        usage.GetProperty("maxTenantBytes").GetInt64().ShouldBe(defaults.MaxTenantBytes);
        usage.GetProperty("maxFileBytes").GetInt64().ShouldBe(defaults.MaxFileBytes);
        usage.GetProperty("tenantBytes").GetInt64().ShouldBe(15 + defaults.FileOverheadBytes, "the tenant total holds the other session's file");
    }

    [Fact]
    public async Task A_session_with_no_record_answers_404()
    {
        await using var host = await StartAsync();

        // Files under a key that no session record and no workflow run anchors.
        await WriteAsync(host, "ghost", Agent, "notes.md", "orphan");

        using var listing = await host.Client.GetAsync(Workspace("ghost"));
        using var file = await host.Client.GetAsync(File("ghost", Agent, "notes.md"));

        listing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        file.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await listing.Content.ReadAsStringAsync()).ShouldNotContain("orphan");
        (await file.Content.ReadAsStringAsync()).ShouldNotContain("orphan");
    }

    [Fact]
    public async Task The_usage_the_endpoint_reports_is_the_usage_the_write_check_refuses_at()
    {
        await using var host = await StartAsync(configureServices: static services =>
            services.Configure<TraconWorkspaceOptions>(static options =>
            {
                options.MaxFileBytes = 1_000;
                options.MaxSessionBytes = 4_000;
            }));
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s1", Agent, "first.md", new string('a', 400));
        await WriteAsync(host, "s1", "reviewer", "second.md", new string('b', 100));

        var usage = (await ListAsync(host, "s1")).GetProperty("usage");
        var used = usage.GetProperty("sessionBytes").GetInt64();
        var overhead = new TraconWorkspaceOptions().FileOverheadBytes;
        used.ShouldBe(400 + 100 + (2 * overhead));

        // The write path the file tools take, over the host's own store and limits.
        var store = host.Services.GetRequiredService<AgentFileStore>();
        var limits = host.Services.GetRequiredService<IOptionsMonitor<TraconWorkspaceOptions>>();
        var workspace = new SessionWorkspaceFileStore(store, AgentFileTreeResolver.Resolve(store), Tenant, Agent, limits);
        var room = (int)(usage.GetProperty("maxSessionBytes").GetInt64() - used - overhead);

        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = Agent, TenantId = Tenant, SessionId = "s1" });

        try
        {
            (await Should.ThrowAsync<TraconException>(async () => await workspace.WriteAsync("third.md", new string('c', room + 1))))
                .Message.ShouldStartWith("Workspace quota reached");

            await workspace.WriteAsync("third.md", new string('c', room));
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }

        (await ListAsync(host, "s1")).GetProperty("usage").GetProperty("sessionBytes").GetInt64().ShouldBe(4_000);
    }

    // ---- Who may read ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Denied_and_missing_sessions_answer_byte_identical_404s(bool file)
    {
        var deny = new[] { false };
        var handler = new SessionReadHandler(() => deny[0]);

        await using var host = await StartAsync(
            ownership: true,
            identity: out var identity,
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IRunAuthorizationHandler>(handler)));
        identity.UserId = "a";
        var uri = file ? File("s1", Agent, "notes.md") : Workspace("s1");

        // 1. No such session.
        var missing = await ReadRawAsync(host, uri);

        // 2. Another user's session, with a file in it.
        await SeedSessionAsync(host, "s1", owner: "b");
        await WriteAsync(host, "s1", Agent, "notes.md", "secret of b");
        var anothers = await ReadRawAsync(host, uri);

        // 3. The caller's own session, refused by the authorization handler.
        await host.Services.GetRequiredService<ISessionStore>().DeleteAsync("s1");
        await SeedSessionAsync(host, "s1", owner: "a");
        deny[0] = true;
        var denied = await ReadRawAsync(host, uri);

        foreach (var answer in new[] { missing, anothers, denied })
        {
            answer.Status.ShouldBe(HttpStatusCode.NotFound);
            answer.ContentType.ShouldBe(missing.ContentType);
            answer.Body.ShouldBe(missing.Body);
        }

        missing.Body.ShouldNotContain("secret of b");

        // And the owner, not refused, reads it.
        deny[0] = false;
        (await ReadRawAsync(host, uri)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_operator_still_gets_404_for_another_users_owned_session()
    {
        await using var host = await StartAsync(
            ownership: true,
            identity: out var identity,
            configureServices: static services => RegisterRolePolicies(services, operatorSatisfied: static () => true));
        await SeedSessionAsync(host, "s1", owner: "b");
        await WriteAsync(host, "s1", Agent, "notes.md", "secret of b");
        identity.UserId = "operator";

        using var listing = await host.Client.GetAsync(Workspace("s1"));
        using var content = await host.Client.GetAsync(File("s1", Agent, "notes.md"));

        listing.StatusCode.ShouldBe(HttpStatusCode.NotFound, "the management policy never opens an owned session");
        content.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Unowned_session_follows_RefuseUnownedSessions_and_the_management_exemption()
    {
        var satisfied = new[] { false };

        await using var host = await StartAsync(
            ownership: true,
            identity: out var identity,
            refuseUnownedSessions: true,
            configureServices: services => RegisterRolePolicies(services, operatorSatisfied: () => satisfied[0]));
        await SeedSessionAsync(host, "legacy", owner: null);
        await WriteAsync(host, "legacy", Agent, "notes.md", "legacy");
        identity.UserId = "a";

        using (var refused = await host.Client.GetAsync(Workspace("legacy")))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        satisfied[0] = true;

        using var allowed = await host.Client.GetAsync(Workspace("legacy"));
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unowned_session_is_readable_while_unowned_sessions_are_not_refused()
    {
        await using var host = await StartAsync(ownership: true, identity: out var identity);
        await SeedSessionAsync(host, "legacy", owner: null);
        identity.UserId = "a";

        using var allowed = await host.Client.GetAsync(Workspace("legacy"));

        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_tenant_total_is_hidden_from_a_user_who_does_not_manage_sessions()
    {
        var satisfied = new[] { false };

        await using var host = await StartAsync(
            ownership: true,
            identity: out var identity,
            configureServices: services => RegisterRolePolicies(services, operatorSatisfied: () => satisfied[0]));
        await SeedSessionAsync(host, "s1", owner: "a");
        await WriteAsync(host, "s1", Agent, "notes.md", "alpha");
        identity.UserId = "a";

        (await ListAsync(host, "s1")).GetProperty("usage").GetProperty("tenantBytes").ValueKind.ShouldBe(JsonValueKind.Null);

        // 🚨 The same registered policy, now satisfied: a gate that ignored its result would have answered the same above.
        satisfied[0] = true;

        (await ListAsync(host, "s1")).GetProperty("usage").GetProperty("tenantBytes").GetInt64().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_key_without_RunsRead_gets_403()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s1", Agent, "notes.md", "alpha");
        var keys = host.Services.GetRequiredService<IApiKeyStore>();
        var writer = (await keys.CreateAsync(new ApiKeyDraft { TenantId = Tenant, Name = "writer", Scopes = [ApiKeyScope.RunsWrite] })).PlaintextKey;
        var reader = (await keys.CreateAsync(new ApiKeyDraft { TenantId = Tenant, Name = "reader", Scopes = [ApiKeyScope.RunsRead] })).PlaintextKey;

        foreach (var uri in new[] { Workspace("s1"), File("s1", Agent, "notes.md") })
        {
            (await SendWithKeyAsync(host, uri, writer)).ShouldBe(HttpStatusCode.Forbidden);
            (await SendWithKeyAsync(host, uri, reader)).ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Another_tenants_session_with_the_same_id_answers_404_and_its_files_never_appear()
    {
        await using var host = await TraconTestHost.StartAsync(static builder => builder
            .AddAgent(TestData.Definition())
            .UseTenancy(static options =>
            {
                options.Enabled = true;
                options.AllowHeaderResolution = true;
            }));
        var sessions = host.Services.GetRequiredService<ISessionStore>();

        using (AmbientTenantScope.Begin("tenant-b"))
        {
            await sessions.SaveAsync(Session("shared", owner: null, tenant: "tenant-b"));
        }

        await WriteAsync(host, "shared", Agent, "notes.md", "secret of tenant b", tenant: "tenant-b");

        var listingA = await ReadRawAsync(host, Workspace("shared"), tenant: "tenant-a");
        var fileA = await ReadRawAsync(host, File("shared", Agent, "notes.md"), tenant: "tenant-a");

        listingA.Status.ShouldBe(HttpStatusCode.NotFound);
        fileA.Status.ShouldBe(HttpStatusCode.NotFound);
        fileA.Body.ShouldNotContain("secret of tenant b");

        // Tenant A opens a session with the same id; it still sees only its own (empty) workspace.
        using (AmbientTenantScope.Begin("tenant-a"))
        {
            await sessions.SaveAsync(Session("shared", owner: null, tenant: "tenant-a"));
        }

        var ownListing = await ReadRawAsync(host, Workspace("shared"), tenant: "tenant-a");
        ownListing.Status.ShouldBe(HttpStatusCode.OK);
        JsonDocument.Parse(ownListing.Body).RootElement.GetProperty("files").GetArrayLength().ShouldBe(0);

        var ownFile = await ReadRawAsync(host, File("shared", Agent, "notes.md"), tenant: "tenant-a");
        ownFile.Status.ShouldBe(HttpStatusCode.NotFound);
        ownFile.Body.ShouldContain("Workspace file not found");
        ownFile.Body.ShouldNotContain("secret of tenant b");

        // Tenant B reads its own.
        var listingB = await ReadRawAsync(host, Workspace("shared"), tenant: "tenant-b");
        listingB.Status.ShouldBe(HttpStatusCode.OK);
        JsonDocument.Parse(listingB.Body).RootElement.GetProperty("totalFiles").GetInt32().ShouldBe(1);
    }

    // ---- A workflow's session ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_workflows_session_lists_the_files_its_steps_wrote_and_answers_404_to_another_user()
    {
        await using var host = await StartAsync(ownership: true, identity: out var identity);
        await WorkflowSessionSeed.RunAsync(host, "wf-a", userId: "a");
        await WriteAsync(host, "wf-a", "writer", "draft.md", "step output");
        identity.UserId = "a";

        var workspace = await ListAsync(host, "wf-a");
        Files(workspace).ShouldBe([("writer", "draft.md", 11L)]);

        using (var content = await host.Client.GetAsync(File("wf-a", "writer", "draft.md")))
        {
            content.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await content.Content.ReadAsStringAsync()).ShouldBe("step output");
        }

        identity.UserId = "b";

        using var refused = await host.Client.GetAsync(Workspace("wf-a"));
        using var refusedFile = await host.Client.GetAsync(File("wf-a", "writer", "draft.md"));
        refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, "another user's workflow session answers like one that does not exist");
        refusedFile.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_workflows_session_in_another_tenant_answers_404()
    {
        await using var host = await StartAsync();
        await WorkflowSessionSeed.RunAsync(host, "wf-other", tenantId: "tenant-b");
        await WriteAsync(host, "wf-other", "writer", "draft.md", "other tenant", tenant: "tenant-b");

        using var refused = await host.Client.GetAsync(Workspace("wf-other"));

        refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // ---- The file ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_file_answers_text_plain_with_nosniff_and_an_encoded_attachment_name()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        const string Text = "<script>alert(1)</script> and \u00E9\u20AC";
        await WriteAsync(host, "s1", Agent, "reports/r\u00E9sum\u00E9 plan.md", Text);

        using var response = await host.Client.GetAsync(File("s1", Agent, "reports/r\u00E9sum\u00E9 plan.md"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/plain");
        response.Content.Headers.ContentType.CharSet.ShouldBe("utf-8");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);

        var disposition = response.Content.Headers.ContentDisposition.ShouldNotBeNull();
        disposition.DispositionType.ShouldBe("attachment");
        disposition.FileNameStar.ShouldBe("r\u00E9sum\u00E9 plan.md", "a name outside ASCII travels as filename*");

        Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()).ShouldBe(Text);
    }

    [Fact]
    public async Task A_plus_sign_in_a_file_name_survives_when_encoded()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s1", Agent, "a+b.txt", "plus");
        await WriteAsync(host, "s1", Agent, "a b.txt", "space");

        using var encoded = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/s1/workspace/file?agent={Agent}&path=a%2Bb.txt", UriKind.Relative));
        using var raw = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/s1/workspace/file?agent={Agent}&path=a+b.txt", UriKind.Relative));

        (await encoded.Content.ReadAsStringAsync()).ShouldBe("plus");
        (await raw.Content.ReadAsStringAsync()).ShouldBe("space", "an unencoded '+' in a query string is a space");
    }

    [Fact]
    public async Task A_backslash_and_edge_slashes_name_the_same_file_the_tools_wrote()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s1", Agent, "notes/plan.md", "alpha");

        foreach (var path in new[] { "notes\\plan.md", "/notes/plan.md", "notes/plan.md/" })
        {
            using var response = await host.Client.GetAsync(File("s1", Agent, path));
            (await response.Content.ReadAsStringAsync()).ShouldBe("alpha", path);
        }
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/../../x")]
    [InlineData("%2e%2e")]
    [InlineData("..%2Fnotes.md")]
    [InlineData("\\..\\notes.md")]
    [InlineData("/../notes.md")]
    [InlineData("notes%0Amd")]
    [InlineData("")]
    [InlineData("%2F")]
    [InlineData("LONG")]
    public async Task Path_traversal_attempts_are_refused_with_400_before_the_session_is_looked_up(string encodedPath)
    {
        var handler = new SessionReadHandler(static () => false);

        await using var host = await StartAsync(configureServices: services => services.Replace(ServiceDescriptor.Singleton<IRunAuthorizationHandler>(handler)));
        await SeedSessionAsync(host, "s1");
        await SeedSessionAsync(host, "s2");
        await WriteAsync(host, "s2", Agent, "notes.md", "secret of s2");
        var value = string.Equals(encodedPath, "LONG", StringComparison.Ordinal) ? new string('a', SessionWorkspacePaths.MaxPathLength) : encodedPath;

        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/s1/workspace/file?agent={Agent}&path={value}", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe("Invalid workspace path");
        body.ShouldNotContain("secret of s2");

        if (Uri.UnescapeDataString(value) is { Length: > 2 } decoded)
        {
            body.ShouldNotContain(decoded, Case.Sensitive, "the refusal does not echo the value it refused");
        }

        handler.SessionReads.ShouldBe(0, "the input is judged before any session gate is asked");
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("..%2Fdrafter")]
    [InlineData("a%2Fb")]
    [InlineData("a%5Cb")]
    [InlineData("~workspace")]
    [InlineData("~workspace2")]
    [InlineData("a%00b")]
    [InlineData("")]
    public async Task An_agent_value_that_is_not_one_segment_is_refused(string encodedAgent)
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");

        using var response = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/s1/workspace/file?agent={encodedAgent}&path=notes.md", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe("Invalid workspace agent");
    }

    [Fact]
    public async Task A_missing_agent_or_path_is_refused_with_400()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");

        using var noAgent = await host.Client.GetAsync(new Uri("/tracon/api/sessions/s1/workspace/file?path=notes.md", UriKind.Relative));
        using var noPath = await host.Client.GetAsync(new Uri($"/tracon/api/sessions/s1/workspace/file?agent={Agent}", UriKind.Relative));

        noAgent.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        noPath.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Invalid_input_answers_the_same_400_for_an_existing_and_a_missing_session()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "exists");

        var existing = await ReadRawAsync(host, new Uri($"/tracon/api/sessions/exists/workspace/file?agent={Agent}&path=..", UriKind.Relative));
        var missing = await ReadRawAsync(host, new Uri($"/tracon/api/sessions/missing/workspace/file?agent={Agent}&path=..", UriKind.Relative));

        existing.Status.ShouldBe(HttpStatusCode.BadRequest);
        missing.Status.ShouldBe(existing.Status);
        missing.Body.ShouldBe(existing.Body);
    }

    [Fact]
    public async Task A_path_names_a_file_only_inside_the_requested_session()
    {
        await using var host = await StartAsync();
        await SeedSessionAsync(host, "s1");
        await SeedSessionAsync(host, "s2");
        await WriteAsync(host, "s2", Agent, "notes.md", "secret of s2");
        var key = SessionWorkspacePaths.Key(Tenant, "s2");

        // The second session's agent and path, asked under the first session.
        var sameName = await ReadRawAsync(host, File("s1", Agent, "notes.md"));
        sameName.Status.ShouldBe(HttpStatusCode.NotFound);
        JsonDocument.Parse(sameName.Body).RootElement.GetProperty("title").GetString().ShouldBe("Workspace file not found");

        // A caller who knows the second session's key cannot climb into it either.
        var climb = await ReadRawAsync(host, File("s1", Agent, $"../../{key}/{Agent}/notes.md"));
        climb.Status.ShouldBe(HttpStatusCode.BadRequest);

        foreach (var answer in new[] { sameName, climb })
        {
            answer.Body.ShouldNotContain("secret of s2");
            answer.Body.ShouldNotContain(key);
        }
    }

    // ---- The store -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_content_protection_the_file_comes_back_as_plain_text()
    {
        const string KeyId = "2026-12";
        const string KeyName = "ContentProtectionKeys:2026-12";
        const string Text = "workspace-plain-text-5b2e91c4 \u00FC";
        var keyBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("workspace-cp-key-material-012345"));
        using var database = new TempSqliteDatabase("workspace-endpoint-protected");

        await using var host = await TraconTestHost.StartAsync(
            configureTracon: builder => builder
                .UseSqlite(database.ConnectionString)
                .AddContentProtection(static options =>
                {
                    options.ActiveKeyId = KeyId;
                    options.Keys[KeyId] = KeyName;
                })
                .AddAgent(TestData.Definition()),
            configureServices: services =>
                services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([new(KeyName, keyBase64)]).Build()));
        await SeedSessionAsync(host, "s1");
        await WriteAsync(host, "s1", Agent, "notes.md", Text);

        SecretHits.FindInBytes(database.ReadAllBytes(), "workspace-plain-text-5b2e91c4").ShouldBeEmpty("the file is not protected at rest, so the read below proves nothing");

        using var content = await host.Client.GetAsync(File("s1", Agent, "notes.md"));
        content.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await content.Content.ReadAsStringAsync()).ShouldBe(Text);

        Files(await ListAsync(host, "s1")).ShouldBe([(Agent, "notes.md", (long)Encoding.UTF8.GetByteCount(Text))], "the size is the text's, not the ciphertext's");
    }

    [Fact]
    public async Task A_store_that_cannot_list_outside_a_run_fails_the_request()
    {
        await using var host = await StartAsync(configureServices: static services =>
            services.Replace(ServiceDescriptor.Singleton<AgentFileStore>(new RunOnlyStore())));
        await SeedSessionAsync(host, "s1");

        HttpResponseMessage? response = null;
        Exception? failure = null;

        try
        {
            response = await host.Client.GetAsync(Workspace("s1"));
        }
        catch (TraconException exception)
        {
            // The test server hands an unhandled exception to the client; a real server answers 500.
            failure = exception;
        }

        using (response)
        {
            // Never a 200 with an empty list: a store that cannot answer must not read as an empty workspace.
            if (failure is null)
            {
                response.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            }
            else
            {
                failure.Message.ShouldBe(RunOnlyStore.Refusal);
            }
        }
    }

    [Fact]
    public async Task A_store_failure_does_not_leak_the_stored_path()
    {
        var root = SessionWorkspacePaths.SessionRoot(Tenant, "s1");

        await using var host = await StartAsync(configureServices: services =>
            services.Replace(ServiceDescriptor.Singleton<AgentFileStore>(new FailingStore(root))));
        await SeedSessionAsync(host, "s1");

        foreach (var uri in new[] { Workspace("s1"), File("s1", Agent, "notes.md") })
        {
            var answer = await ReadRawAsync(host, uri);

            answer.Status.ShouldBe(HttpStatusCode.ServiceUnavailable, answer.Body);
            answer.Body.ShouldNotContain(SessionWorkspacePaths.Key(Tenant, "s1"));
            answer.Body.ShouldNotContain("~workspace");
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------

    private static Uri Workspace(string sessionId, string query = "")
        => new($"/tracon/api/sessions/{Uri.EscapeDataString(sessionId)}/workspace{query}", UriKind.Relative);

    private static Uri File(string sessionId, string agent, string path)
        => new(
            $"/tracon/api/sessions/{Uri.EscapeDataString(sessionId)}/workspace/file?agent={Uri.EscapeDataString(agent)}&path={Uri.EscapeDataString(path)}",
            UriKind.Relative);

    private static async Task<JsonElement> ListAsync(TraconTestHost host, string sessionId, string query = "")
    {
        using var response = await host.Client.GetAsync(Workspace(sessionId, query));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static List<(string Agent, string Path, long Bytes)> Files(JsonElement workspace)
        => [.. workspace.GetProperty("files").EnumerateArray().Select(static file => (
            file.GetProperty("agent").GetString()!,
            file.GetProperty("path").GetString()!,
            file.GetProperty("bytes").GetInt64()))];

    private static async Task<(HttpStatusCode Status, string? ContentType, string Body)> ReadRawAsync(TraconTestHost host, Uri uri, string? tenant = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);

        if (tenant is not null)
        {
            request.Headers.Add("X-Tracon-Tenant", tenant);
        }

        using var response = await host.Client.SendAsync(request);

        return (response.StatusCode, response.Content.Headers.ContentType?.ToString(), Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()));
    }

    private static async Task<HttpStatusCode> SendWithKeyAsync(TraconTestHost host, Uri uri, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        using var response = await host.Client.SendAsync(request);

        return response.StatusCode;
    }

    private static SessionRecord Session(string sessionId, string? owner, string tenant = Tenant)
        => new()
        {
            Id = sessionId,
            AgentName = Agent,
            State = JsonDocument.Parse("{}").RootElement.Clone(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            TenantId = tenant,
            OwnerId = owner,
        };

    private static async Task SeedSessionAsync(TraconTestHost host, string sessionId, string? owner = null)
        => await host.Services.GetRequiredService<ISessionStore>().SaveAsync(Session(sessionId, owner));

    /// <summary>Writes a file where the file tools of <paramref name="agent"/> would have written it in the session.</summary>
    private static async Task WriteAsync(TraconTestHost host, string sessionId, string agent, string path, string content, string tenant = Tenant)
    {
        TraconRunContext.SetCurrent(new AgentRunScope { RunId = Guid.NewGuid(), RootRunId = Guid.NewGuid(), AgentName = agent, TenantId = tenant });

        try
        {
            await host.Services.GetRequiredService<AgentFileStore>()
                .WriteAsync(SessionWorkspacePaths.AgentRoot(tenant, sessionId, agent) + "/" + path, content);
        }
        finally
        {
            TraconRunContext.SetCurrent(null);
        }
    }

    private static Task<TraconTestHost> StartAsync(Action<IServiceCollection>? configureServices = null)
        => StartAsync(ownership: false, out _, configureServices: configureServices);

    private static Task<TraconTestHost> StartAsync(
        bool ownership,
        out SwitchableAttribution identity,
        bool refuseUnownedSessions = false,
        Action<IServiceCollection>? configureServices = null)
    {
        var attribution = new SwitchableAttribution();
        identity = attribution;

        return TraconTestHost.StartAsync(
            static builder => builder.AddAgent(TestData.Definition()).UseWorkflows(),
            configureServices: services =>
            {
                if (ownership)
                {
                    services.Configure<TraconSessionOwnershipOptions>(options =>
                    {
                        options.Enabled = true;
                        options.RequireAuthenticatedOwner = true;
                        options.RefuseUnownedSessions = refuseUnownedSessions;
                    });
                    services.Replace(ServiceDescriptor.Singleton<IRunAttributionContext>(attribution));
                }

                configureServices?.Invoke(services);
            });
    }

    /// <summary>Registers the three role policies; Reader and Admin always pass, Operator asks <paramref name="operatorSatisfied"/>.</summary>
    private static void RegisterRolePolicies(IServiceCollection services, Func<bool> operatorSatisfied)
        => TestAuthenticationHandler.Add(services)
            .AddAuthorizationBuilder()
            .AddPolicy(TraconPolicies.Reader, static policy => policy.RequireAssertion(static _ => true))
            .AddPolicy(TraconPolicies.Operator, policy => policy.RequireAssertion(_ => operatorSatisfied()))
            .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAssertion(static _ => true));

    /// <summary>An identity the test changes between requests, so several users share one host and one store.</summary>
    private sealed class SwitchableAttribution : IRunAttributionContext
    {
        public string? UserId { get; set; }

        public IReadOnlyDictionary<string, string>? Labels => null;
    }

    /// <summary>An authorization handler that allows runs and denies a session read when told to, counting the reads.</summary>
    private sealed class SessionReadHandler(Func<bool> deny) : IRunAuthorizationHandler
    {
        private int _sessionReads;

        public int SessionReads => Volatile.Read(ref _sessionReads);

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(RunAuthorizationResult.Allow());

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sessionReads);

            return ValueTask.FromResult(deny() ? RunAuthorizationResult.Deny("no") : RunAuthorizationResult.Allow());
        }
    }

    /// <summary>A store that, like the SQL store without its directory operations, needs a run for every call.</summary>
    private sealed class RunOnlyStore : AgentFileStore
    {
        public const string Refusal = "This store can only be used within an active run.";

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default) => Refuse<string?>();

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default) => Refuse<bool>();

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => Refuse<bool>();

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) => Refuse<bool>();

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Refuse<bool>();

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => Refuse<IReadOnlyList<FileStoreEntry>>();

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => Refuse<IReadOnlyList<FileSearchResult>>();

        private static Task<T> Refuse<T>()
            => TraconRunContext.Current is null
                ? Task.FromException<T>(new TraconException(Refusal))
                : throw new InvalidOperationException("Not expected in this test.");
    }

    /// <summary>A store whose database is down, with a provider message that names the stored path.</summary>
    private sealed class FailingStore(string root) : AgentFileStore
    {
        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default) => Fail<string?>();

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default) => Fail<bool>();

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => Fail<bool>();

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default) => Fail<bool>();

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Fail<bool>();

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => Fail<IReadOnlyList<FileStoreEntry>>();

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
            => Fail<IReadOnlyList<FileSearchResult>>();

        private Task<T> Fail<T>() => Task.FromException<T>(new TimeoutException($"Timed out reading '/{root}/{Agent}/notes.md'."));
    }
}
#pragma warning restore MAAI001
